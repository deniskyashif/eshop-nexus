using System.ComponentModel;
using EShop.Contracts;
using EShop.Nexus;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace EShop.Inventory;

public sealed record ProductStock(string Sku, string WarehouseId, int Quantity);

public sealed class StockDb(DbContextOptions<StockDb> options) : DbContext(options)
{
    public DbSet<ProductStock> Stock => Set<ProductStock>();
    public DbSet<Reservation> Holds => Set<Reservation>();
    public DbSet<FinalOrder> Finished => Set<FinalOrder>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema("inventory");
        model.Entity<ProductStock>().HasKey(x => new { x.Sku, x.WarehouseId });
        model.Entity<Reservation>().HasKey(x => x.OfferId);
        model.Entity<Reservation>().Property(x => x.Status).IsConcurrencyToken();
        model.Entity<FinalOrder>().HasKey(x => x.OrderId);
        model.Entity<ProductStock>().HasData(
            new ProductStock("DESK-OAK-140", "UTR-01", 0),
            new ProductStock("DESK-OAK-140", "AMS-01", 5),
            new ProductStock("DESK-BLACK-140", "UTR-01", 3),
            new ProductStock("DESK-WHITE-140", "UTR-01", 0),
            new ProductStock("LAPTOP-01", "CHI-01", 10));
    }
}

public sealed record FinalOrder(string OrderId, bool Dispatched);
public sealed record ExpireHold(Guid OfferId) : ICommand;
public sealed record Reservation(
    Guid OfferId,
    string OrderId,
    string WarehouseId,
    string Sku,
    int Quantity,
    DateTimeOffset ExpiresAt)
{
    public string Status { get; set; } = "Held";
}

[McpServerToolType]
public sealed class Availability(StockDb db)
{
    [McpMeta(McpRoleAuthorization.RequiredRole, "Inventory.Read")]
    [McpServerTool(Name = "ListInventory", ReadOnly = true)]
    [Description("List available stock for every product and warehouse.")]
    public Task<ProductStock[]> ListInventory() => db.Stock.OrderBy(x => x.Sku).ToArrayAsync();

    [McpMeta(McpRoleAuthorization.RequiredRole, "Inventory.Read")]
    [McpServerTool(Name = "FindAlternatives", ReadOnly = true)]
    [Description("Find products in stock that could replace the given product, and where they are available.")]
    public Task<ProductStock[]> FindAlternatives(string sku = "DESK-OAK-140") => db.Stock
        .Where(x => x.Quantity > 0 && (x.Sku == sku || (sku.StartsWith("DESK-") && x.Sku.StartsWith("DESK-"))))
        .ToArrayAsync();

    [McpMeta(McpRoleAuthorization.RequiredRole, "Inventory.Read")]
    [McpServerTool(Name = "GetStockLevel", ReadOnly = true)]
    [Description("Check how many units of a product a warehouse has available.")]
    public async Task<ProductStock> GetStockLevel(string sku, string warehouseId) =>
        await db.Stock.FindAsync(sku, warehouseId) ?? throw DomainError.NotFound("Unknown stock location.");
}

public sealed class Reservations(StockDb db) :
    IHandleMessages<HoldStock>,
    IHandleMessages<ExpireHold>,
    IHandleMessages<ConfirmHold>,
    IHandleMessages<ReleaseHold>,
    IHandleMessages<OrderCancelled>,
    IHandleMessages<OrderDispatched>
{
    public async Task Handle(HoldStock message, IMessageHandlerContext context)
    {
        db.Join(context.SynchronizedStorageSession);
        var ct = context.CancellationToken;
        var hold = await db.Holds.FindAsync([message.OfferId], ct);
        if (hold is null && message.Quantity > 0 && message.ExpiresAt > DateTimeOffset.UtcNow &&
            !await db.Finished.AnyAsync(x => x.OrderId == message.OrderId, ct))
        {
            var changed = await db.Stock
                .Where(x => x.Sku == message.Sku && x.WarehouseId == message.WarehouseId &&
                    x.Quantity >= message.Quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Quantity, x => x.Quantity - message.Quantity), ct);
            if (changed == 1)
            {
                hold = new Reservation(
                    message.OfferId,
                    message.OrderId,
                    message.WarehouseId,
                    message.Sku,
                    message.Quantity,
                    message.ExpiresAt);
                db.Holds.Add(hold);
                await db.SaveChangesAsync(ct);
                // Inventory can free the hold even if Fulfillment is offline at the deadline.
                var expiry = new SendOptions();
                expiry.RouteToThisEndpoint();
                expiry.DoNotDeliverBefore(message.ExpiresAt);
                await context.Send(new ExpireHold(message.OfferId), expiry);
            }
        }
        await context.Reply(new HoldResult(message.OrderId, message.OfferId, hold?.Status == "Held"));
    }

    public async Task Handle(ConfirmHold message, IMessageHandlerContext context)
    {
        db.Join(context.SynchronizedStorageSession);
        var hold = await db.Holds.FindAsync([message.OfferId], context.CancellationToken);
        if (hold is { Status: "Held" } && hold.OrderId == message.OrderId)
        {
            if (hold.ExpiresAt > DateTimeOffset.UtcNow)
                hold.Status = "Confirmed";
            else
                await Release(hold, context.CancellationToken);
            await db.SaveChangesAsync(context.CancellationToken);
        }
        await context.Reply(new Confirmation(message.OrderId, message.OfferId, hold?.Status == "Confirmed"));
    }

    public async Task Handle(ReleaseHold message, IMessageHandlerContext context)
    {
        db.Join(context.SynchronizedStorageSession);
        var hold = await db.Holds.FindAsync([message.OfferId], context.CancellationToken);
        if (hold is { Status: "Held" } && hold.OrderId == message.OrderId)
        {
            await Release(hold, context.CancellationToken);
            await db.SaveChangesAsync(context.CancellationToken);
        }
        await context.Reply(new HoldReleased(message.OrderId, message.OfferId));
    }

    public async Task Handle(ExpireHold message, IMessageHandlerContext context)
    {
        db.Join(context.SynchronizedStorageSession);
        var hold = await db.Holds.FindAsync([message.OfferId], context.CancellationToken);
        if (hold is { Status: "Held" })
        {
            await Release(hold, context.CancellationToken);
            await db.SaveChangesAsync(context.CancellationToken);
        }
    }

    public Task Handle(OrderCancelled message, IMessageHandlerContext context) =>
        Finish(message.OrderId, false, context);

    public Task Handle(OrderDispatched message, IMessageHandlerContext context) =>
        Finish(message.OrderId, true, context);

    private async Task Finish(string orderId, bool dispatched, IMessageHandlerContext context)
    {
        db.Join(context.SynchronizedStorageSession);
        // A cancellation can arrive before the initial hold request.
        if (await db.Finished.FindAsync([orderId], context.CancellationToken) is not null)
            return;
        db.Finished.Add(new FinalOrder(orderId, dispatched));
        var holds = await db.Holds
            .Where(x => x.OrderId == orderId && x.Status != "Released")
            .ToListAsync(context.CancellationToken);
        foreach (var hold in holds)
        {
            if (dispatched)
                hold.Status = "Consumed";
            else
                await Release(hold, context.CancellationToken);
        }
        await db.SaveChangesAsync(context.CancellationToken);
    }

    private async Task Release(Reservation hold, CancellationToken cancellationToken)
    {
        hold.Status = "Released";
        await db.Stock
            .Where(x => x.Sku == hold.Sku && x.WarehouseId == hold.WarehouseId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(x => x.Quantity, x => x.Quantity + hold.Quantity),
                cancellationToken);
    }
}
