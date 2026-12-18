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

[McpServerToolType]
public sealed class FulfillmentApi(
    FulfillmentDb db,
    ITransactionalSession session,
    IHttpContextAccessor http)
{
    [McpMeta(McpRoleAuthorization.RequiredRole, "Fulfillment.Read")]
    [McpServerTool(Name = "GetStatus", ReadOnly = true)]
    public async Task<Progress> GetStatus(string orderId) =>
        await db.Progress.FindAsync(orderId) ?? new Progress(orderId) { Stage = "No fulfillment record yet" };

    [McpMeta(McpRoleAuthorization.RequiredRole, "Fulfillment.Read")]
    [McpServerTool(Name = "GetDeliveryOptions", ReadOnly = true)]
    [Description("Demo delivery estimates to Utrecht. Cross-check with Inventory_FindAlternatives for actual stock.")]
    public string GetDeliveryOptions() => """
        AMS-01: Saturday delivery, EUR 45 extra. UTR-01: Friday collection 14:00–18:00, free.
        Compare available desks of the same dimensions. Only an actual hold secures stock.
        """;

    [McpMeta(McpRoleAuthorization.RequiredRole, "Fulfillment.Approve")]
    [McpServerTool(Name = "ListPendingApprovals", ReadOnly = true)]
    public Task<Progress[]> ListPendingApprovals() => db.Progress
        .Where(p => p.Stage == "AwaitingApproval" && p.ExpiresAt > DateTimeOffset.UtcNow)
        .OrderBy(p => p.ExpiresAt)
        .ToArrayAsync();

    [McpMeta(McpRoleAuthorization.RequiredRole, "Fulfillment.Approve")]
    [McpMeta("eshop.nexus/userOnly", true)]
    [McpServerTool(Name = "DecideWarehouseChange", Destructive = true)]
    public async Task<Progress> DecideWarehouseChange(Guid offerId, bool approved)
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
