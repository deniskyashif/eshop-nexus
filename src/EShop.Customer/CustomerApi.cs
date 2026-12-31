using System.ComponentModel;
using System.Text.RegularExpressions;
using EShop.Nexus;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace EShop.Customer;

public sealed record Profile(string CustomerId, string Name)
{
    public int LoyaltyPoints { get; set; }
    public string[] Interactions { get; set; } = [];
}

public sealed record Award(string OrderId, string CustomerId, int Points);

public sealed record Conversation(
    string ConversationId,
    string CustomerId,
    DateOnly OccurredOn,
    string Channel,
    string Transcript);

public sealed class CustomerDb(DbContextOptions<CustomerDb> options) : DbContext(options)
{
    public DbSet<Profile> Profiles => Set<Profile>();
    public DbSet<Award> Awards => Set<Award>();
    public DbSet<Conversation> Conversations => Set<Conversation>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema("customer");
        model.Entity<Profile>().HasKey(x => x.CustomerId);
        model.Entity<Award>().HasKey(x => x.OrderId);
        model.Entity<Conversation>().HasKey(x => x.ConversationId);
        model.Entity<Conversation>().HasData(
            new Conversation("CALL-2031", "CUST-901", new DateOnly(2026, 12, 21), "Phone", """
                Emma: The oak desk I received this morning has a deep scratch across the top.
                Sam (Customer Support): I'm sorry about that. I'll add 100 goodwill points to your account
                once the replacement is arranged.
                Emma: Thank you. I still need a desk before we open.
                """),
            new Conversation("EMAIL-2044", "CUST-901", new DateOnly(2026, 12, 23), "Email", """
                From Emma, about ORD-8472: I've heard nothing since I spoke to Sam (call CALL-2031).
                Please refund me immediately.
                """),
            new Conversation("CHAT-1890", "CUST-901", new DateOnly(2026, 10, 5), "Chat", """
                Emma asked whether the oak desk is available 140 cm wide. Support confirmed that it is.
                """));
        model.Entity<Profile>().HasData(new Profile("CUST-901", "Emma") { LoyaltyPoints = 1200 });
    }
}

[McpServerToolType]
public sealed partial class CustomerApi(CustomerDb db)
{
    [McpMeta(McpRoleAuthorization.RequiredRole, "Customer.Read")]
    [McpServerTool(Name = "ListCustomers", ReadOnly = true)]
    [Description("List customers with their loyalty points.")]
    public Task<Profile[]> ListCustomers() => db.Profiles.ToArrayAsync();

    [McpMeta(McpRoleAuthorization.RequiredRole, "Customer.Read")]
    [McpServerTool(Name = "GetCustomerProfile", ReadOnly = true)]
    [Description("Retrieve a customer's profile, loyalty points and past interactions.")]
    public async Task<Profile> GetCustomerProfile(string customerId) =>
        await db.Profiles.FindAsync(customerId) ?? throw DomainError.NotFound("Unknown customer.");

    [McpMeta(McpRoleAuthorization.RequiredRole, "Customer.Write")]
    [McpServerTool(Name = "CreateCustomer", Destructive = false)]
    [Description("Create a customer.")]
    public async Task<Profile> CreateCustomer(string name)
    {
        Guard.Required(name, nameof(name));
        var customer = new Profile($"CUST-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}", name.Trim());
        db.Profiles.Add(customer);
        await db.SaveChangesAsync();
        return customer;
    }

    [McpMeta(McpRoleAuthorization.RequiredRole, "Customer.Loyalty")]
    [McpServerTool(Name = "AwardGoodwillPoints", Destructive = false, Idempotent = true)]
    [Description("Award goodwill points for an order. Each order allows one award. Only award requested points.")]
    public async Task<Profile> AwardGoodwillPoints(
        string customerId,
        int points,
        [Description("The order the award is for, e.g. ORD-8472.")] string orderId)
    {
        Guard.Required(orderId, nameof(orderId));
        orderId = orderId.Trim().ToUpperInvariant();
        // The ID is the idempotency key, so free text would allow a second award. Customer doesn't own orders and
        // can't check that the order exists.
        if (!OrderNumber().IsMatch(orderId))
            throw DomainError.BadRequest($"'{orderId}' is not an order number.");
        Guard.Positive(points, nameof(points));
        await using var transaction = await db.Database.BeginTransactionAsync();
        var customer = await Lock(customerId);
        var award = new Award(orderId, customerId, points);
        var existing = await db.Awards.FindAsync(orderId);
        if (existing is not null && existing != award)
            throw DomainError.Conflict("This order already has a different goodwill award.");
        if (existing is null)
        {
            db.Awards.Add(award);
            customer.LoyaltyPoints = checked(customer.LoyaltyPoints + points);
            await db.SaveChangesAsync();
        }
        await transaction.CommitAsync();
        return customer;
    }

    [McpMeta(McpRoleAuthorization.RequiredRole, "Customer.Write")]
    [McpServerTool(Name = "LogInteraction", Destructive = false)]
    [Description("Record a note about a customer interaction.")]
    public async Task<Profile> LogInteraction(string customerId, string note)
    {
        Guard.Required(note, nameof(note));
        await using var transaction = await db.Database.BeginTransactionAsync();
        var customer = await Lock(customerId);
        customer.Interactions = [.. customer.Interactions, note];
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return customer;
    }

    [GeneratedRegex(@"^ORD-([0-9]{1,10}|[0-9A-F]{32})\z")]
    private static partial Regex OrderNumber();

    private async Task<Profile> Lock(string id) => await db.Profiles
        .FromSql($"SELECT * FROM customer.\"Profiles\" WHERE \"CustomerId\" = {id} FOR UPDATE")
        .SingleOrDefaultAsync() ?? throw DomainError.NotFound("Unknown customer.");
}
