using System.ComponentModel;
using EShop.Nexus;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
using NServiceBus.TransactionalSession;

namespace EShop.Fulfillment;

public sealed record Progress(string OrderId)
{
    public string Stage { get; set; } = "Submitted";
    public Guid OfferId { get; set; }
    public string WarehouseId { get; set; } = "";
    public decimal ExtraCost { get; set; }
    public DateOnly? RequestedDeliveryBy { get; set; }
    public string? ReplacementReason { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string? DecidedBy { get; set; }
}

public sealed class FulfillmentDb(DbContextOptions<FulfillmentDb> options) : DbContext(options)
{
    public DbSet<Progress> Progress => Set<Progress>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema("fulfillment");
        var rows = model.Entity<Progress>();
        rows.HasKey(x => x.OrderId);
        rows.Property(x => x.Stage).IsConcurrencyToken();
    }
}

public sealed record Decision(string OrderId, Guid OfferId, bool Approved) : ICommand;

public sealed record DeliveryAlternative(string Product, string Warehouse);

public sealed record DeliveryOption(
    string Product,
    string WarehouseId,
    string Method,
    DateOnly EstimatedArrival,
    decimal ExtraCost,
    bool RequiresManagerApproval,
    bool MeetsRequestedDate);

[McpServerToolType]
public sealed class FulfillmentApi(
    FulfillmentDb db,
    ITransactionalSession session,
    IHttpContextAccessor http)
{
    [McpMeta(McpRoleAuthorization.RequiredRole, "Fulfillment.Read")]
    [McpServerTool(Name = "GetStatus", ReadOnly = true)]
    [Description("Check the fulfillment progress of an order, including any offer awaiting approval.")]
    public async Task<Progress> GetStatus(string orderId) =>
        await db.Progress.FindAsync(orderId) ?? new Progress(orderId) { Stage = "No fulfillment record yet" };

    [McpMeta(McpRoleAuthorization.RequiredRole, "Fulfillment.Read")]
    [McpServerTool(Name = "GetDeliveryOptions", ReadOnly = true)]
    [Description("Estimate delivery or collection for alternatives returned by Inventory_FindAlternatives, and whether " +
        "each needs a manager's approval. Estimates don't hold stock.")]
    public async Task<DeliveryOption[]> GetDeliveryOptions(
        string orderId,
        [Description("Every product and warehouse to compare, as returned by Inventory_FindAlternatives.")]
        DeliveryAlternative[] alternatives,
        [Description("Defaults to the date requested for the order, if any.")]
        DateOnly? requestedDeliveryBy = null)
    {
        var progress = await GetStatus(orderId);
        var deadline = requestedDeliveryBy ?? progress.RequestedDeliveryBy;
        // Before a replacement is requested, estimate for a damaged order: the only reason Orders accepts.
        var allowance = ShippingPolicy.AllowanceFor(progress.ReplacementReason ?? ShippingPolicy.Damaged);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return [.. alternatives.Select(alternative =>
        {
            var (method, arrival) = alternative.Warehouse switch
            {
                "AMS-01" => ("Saturday delivery", Next(today, DayOfWeek.Saturday)),
                "UTR-01" => ("Friday collection 14:00–18:00", Next(today, DayOfWeek.Friday)),
                _ => throw DomainError.BadRequest($"No delivery route from warehouse '{alternative.Warehouse}'.")
            };
            var extraCost = ShippingPolicy.ExtraCost(alternative.Warehouse);
            return new DeliveryOption(
                alternative.Product,
                alternative.Warehouse,
                method,
                arrival,
                extraCost,
                RequiresManagerApproval: extraCost > allowance,
                MeetsRequestedDate: deadline is null || arrival <= deadline);
        })];
    }

    private static DateOnly Next(DateOnly date, DayOfWeek dayOfWeek)
    {
        var days = ((int)dayOfWeek - (int)date.DayOfWeek + 7) % 7;
        return date.AddDays(days == 0 ? 7 : days);
    }

    [McpMeta(McpRoleAuthorization.RequiredRole, "Fulfillment.Approve")]
    [McpServerTool(Name = "ListPendingApprovals", ReadOnly = true)]
    [Description("List shipping expenses awaiting a manager's decision.")]
    public Task<Progress[]> ListPendingApprovals() => db.Progress
        .Where(p => p.Stage == "AwaitingApproval" && p.ExpiresAt > DateTimeOffset.UtcNow)
        .OrderBy(p => p.ExpiresAt)
        .ToArrayAsync();

    public async Task<Progress> DecideShippingExpense(Guid offerId, bool approved)
    {
        await db.Begin(session);
        var item = await db.Progress.SingleOrDefaultAsync(p => p.OfferId == offerId);
        if (item is not { Stage: "AwaitingApproval" } || item.ExpiresAt <= DateTimeOffset.UtcNow)
            throw DomainError.Conflict("Offer no longer pending.");
        item.DecidedBy = http.HttpContext?.User.UserId() ?? "anonymous";
        item.Stage = approved ? "ApprovalSubmitted" : "DeclineSubmitted";
        try
        {
            await db.SaveChangesAsync();
            await session.SendLocal(new Decision(item.OrderId, offerId, approved));
            await session.Commit();
            return item;
        }
        catch (DbUpdateConcurrencyException)
        {
            throw DomainError.Conflict("Another decision or expiry won the race.");
        }
    }
}
