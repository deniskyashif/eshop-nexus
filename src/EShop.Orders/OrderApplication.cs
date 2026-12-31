using System.ComponentModel;
using EShop.Contracts;
using EShop.Nexus;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
using NServiceBus.TransactionalSession;

namespace EShop.Orders;

internal static class OrderApplication
{
    public static async Task Run(WebApplicationBuilder builder)
    {
        builder.AddEndpoint<OrdersDb>("Orders");
        builder.Services.AddScoped<OrdersApi>();
        var tools = builder.Services
            .AddMcpServer(o => o.ServerInstructions = """
                PlaceOrder accepts a new order for asynchronous fulfillment. Check customer and inventory first.
                For a damaged item use RequestReplacement on the existing order. Never release inventory manually.
                Check Fulfillment_GetStatus for progress. Accepted does not mean dispatched or approved.
                """)
            .WithTools<OrdersApi>();
        var auth = builder.AddEShopAuth(tools);
        var app = builder.Build();
        await app.Initialize<OrdersDb>("ordering");
        var orders = app.MapGroup("/orders");
        orders.MapGet("", (OrdersApi api) => api.ListOrders()).RequireRole(auth, "Orders.Read");
        orders.MapGet("/{id}", (OrdersApi api, string id) => api.GetOrderDetails(id))
            .RequireRole(auth, "Orders.Read");
        orders.MapPost("", async (OrdersApi api, CreateOrderRequest request) =>
        {
            var order = await api.PlaceOrder(
                request.CustomerId,
                request.Sku,
                request.Quantity,
                request.WarehouseId);
            return Results.Accepted($"/orders/{order.OrderId}", order);
        }).RequireRole(auth, "Orders.Place");
        orders.MapPost("/{id}/replacement", (OrdersApi api, string id, ReplacementRequest request) =>
            api.RequestReplacement(id, request.Product, request.RequestedDeliveryBy))
            .RequireRole(auth, "Orders.Place");
        orders.MapPost("/{id}/cancel", (OrdersApi api, string id) => api.CancelOrder(id))
            .RequireRole(auth, "Orders.Cancel");
        orders.MapPost("/{id}/dispatch", (OrdersApi api, string id) => api.ShipOrder(id))
            .RequireRole(auth, "Orders.Fulfill");
        app.MapEShopMcp(auth);
        await app.RunAsync();
    }
}

public sealed record ReplacementRequest(string? Product, DateOnly? RequestedDeliveryBy);

public sealed record Order(
    string OrderId,
    string CustomerId,
    string Sku,
    int Quantity,
    string Status,
    string WarehouseId,
    DateOnly? RequestedDeliveryBy = null);

public sealed class OrdersDb(DbContextOptions<OrdersDb> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema("ordering");
        var orders = model.Entity<Order>();
        orders.Property(x => x.Status).IsConcurrencyToken();
        orders.Property<string>("SubmittedBy");
        orders.HasData(new Order("ORD-8472", "CUST-901", "DESK-OAK-140", 1, "Damaged", "UTR-01"));
    }
}

[McpServerToolType]
public sealed class OrdersApi(
    OrdersDb db,
    ITransactionalSession session,
    IHttpContextAccessor http)
{
    [McpMeta(McpRoleAuthorization.RequiredRole, "Orders.Read")]
    [McpServerTool(Name = "ListOrders", ReadOnly = true)]
    [Description("List all orders with their status, product and warehouse.")]
    public Task<Order[]> ListOrders() => db.Orders.OrderBy(x => x.OrderId).ToArrayAsync();

    [McpMeta(McpRoleAuthorization.RequiredRole, "Orders.Read")]
    [McpServerTool(Name = "GetOrderDetails", ReadOnly = true)]
    [Description("Retrieve an order by its order number, e.g. ORD-8472.")]
    public async Task<Order> GetOrderDetails(string orderId) =>
        await db.Orders.FindAsync(orderId) ?? throw DomainError.NotFound("Order not found.");

    [McpMeta(McpRoleAuthorization.RequiredRole, "Orders.Place")]
    [McpServerTool(Name = "PlaceOrder", Destructive = false)]
    [Description("Submit a new order once. Returns Accepted; fulfillment runs asynchronously.")]
    public async Task<Order> PlaceOrder(string customerId, string sku, int quantity, string warehouseId)
    {
        Guard.Required(customerId, nameof(customerId));
        Guard.Required(sku, nameof(sku));
        Guard.Required(warehouseId, nameof(warehouseId));
        Guard.Positive(quantity, nameof(quantity));
        await db.Begin(session);
        var order = new Order($"ORD-{Guid.NewGuid():N}", customerId, sku, quantity, "Accepted", warehouseId);
        db.Add(order);
        return await Submit(order);
    }

    [McpMeta(McpRoleAuthorization.RequiredRole, "Orders.Place")]
    [McpServerTool(Name = "RequestReplacement", Destructive = false)]
    [Description("Request a replacement for a damaged order with an optional product and requested delivery date. " +
        "Fulfillment checks stock and obtains any approval.")]
    public async Task<Order> RequestReplacement(
        string orderId,
        string? product = null,
        DateOnly? requestedDeliveryBy = null)
    {
        if (requestedDeliveryBy < DateOnly.FromDateTime(DateTime.UtcNow))
            throw DomainError.BadRequest("The requested delivery date is in the past.");
        await db.Begin(session);
        var order = await GetOrderDetails(orderId);
        if (order.Status != "Damaged")
            throw DomainError.Conflict("Only damaged orders can start replacement.");
        return await Submit(order with
        {
            Sku = string.IsNullOrWhiteSpace(product) ? order.Sku : product,
            RequestedDeliveryBy = requestedDeliveryBy,
            Status = "Accepted"
        }, replacementReason: order.Status);
    }

    private async Task<Order> Submit(Order order, string? replacementReason = null)
    {
        var entry = db.Orders.Local.FindEntry(order.OrderId)!;
        entry.Property("SubmittedBy").CurrentValue = http.HttpContext?.User.UserId() ?? "anonymous";
        await session.Publish(new OrderReadyForFulfillment(
            order.OrderId,
            order.Sku,
            order.Quantity,
            order.WarehouseId,
            order.RequestedDeliveryBy,
            replacementReason));
        return await Commit(order);
    }

    [McpMeta(McpRoleAuthorization.RequiredRole, "Orders.Cancel")]
    [McpServerTool(Name = "CancelOrder", Destructive = true)]
    [Description("Cancel an order that has not shipped. Reserved stock is released automatically.")]
    public async Task<Order> CancelOrder(string orderId)
    {
        await db.Begin(session);
        var order = await GetOrderDetails(orderId);
        if (order.Status is "Cancelled" or "Shipped")
            throw DomainError.Conflict("This order cannot be cancelled.");
        await session.Publish(new OrderCancelled(orderId));
        return await Commit(order with { Status = "Cancelled" });
    }

    [McpMeta(McpRoleAuthorization.RequiredRole, "Orders.Fulfill")]
    [McpServerTool(Name = "ShipOrder", Destructive = true)]
    [Description("Dispatch an order that is ReadyForDispatch.")]
    public async Task<Order> ShipOrder(string orderId)
    {
        await db.Begin(session);
        var order = await GetOrderDetails(orderId);
        if (order.Status != "ReadyForDispatch")
            throw DomainError.Conflict("Await fulfillment before dispatching.");
        await session.Publish(new OrderDispatched(orderId));
        return await Commit(order with { Status = "Shipped" });
    }

    private async Task<Order> Commit(Order order)
    {
        db.Orders.Local.FindEntry(order.OrderId)!.CurrentValues.SetValues(order);
        try
        {
            await db.SaveChangesAsync();
            await session.Commit();
            return order;
        }
        catch (DbUpdateConcurrencyException)
        {
            throw DomainError.Conflict("Order changed. Refresh before acting.");
        }
    }
}

public sealed class OrderProgress(OrdersDb db) : IHandleMessages<ReadyForDispatch>
{
    public async Task Handle(ReadyForDispatch message, IMessageHandlerContext context)
    {
        db.Join(context.SynchronizedStorageSession);
        await db.Orders
            .Where(x => x.OrderId == message.OrderId && x.Status == "Accepted")
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.Status, "ReadyForDispatch")
                .SetProperty(x => x.WarehouseId, message.WarehouseId), context.CancellationToken);
    }
}
