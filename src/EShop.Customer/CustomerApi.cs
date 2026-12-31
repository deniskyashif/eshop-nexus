using System.ComponentModel;
using EShop.Nexus;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace EShop.Customer;

public sealed record Profile(string CustomerId, string Name)
{
    public int LoyaltyPoints { get; set; }
    public string[] Interactions { get; set; } = [];
}

public sealed record Award(string AwardId, string CustomerId, int Points);

public sealed class CustomerDb(DbContextOptions<CustomerDb> options) : DbContext(options)
{
    public DbSet<Profile> Profiles => Set<Profile>();
    public DbSet<Award> Awards => Set<Award>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema("customer");
        model.Entity<Profile>().HasKey(x => x.CustomerId);
        model.Entity<Profile>().HasData(new Profile("CUST-901", "Emma") { LoyaltyPoints = 1200 });
    }
}

[McpServerToolType]
public sealed class CustomerApi(CustomerDb db)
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
    [Description("Use the order ID as awardId for the one goodwill award per order. Only award requested points.")]
    public async Task<Profile> AwardGoodwillPoints(string customerId, int points, string awardId)
    {
        Guard.Required(awardId, nameof(awardId));
        Guard.Positive(points, nameof(points));
        await using var transaction = await db.Database.BeginTransactionAsync();
        var customer = await Lock(customerId);
        var award = new Award(awardId, customerId, points);
        var existing = await db.Awards.FindAsync(awardId);
        if (existing is not null && existing != award)
            throw DomainError.Conflict("The award ID already identifies another award.");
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

    private async Task<Profile> Lock(string id) => await db.Profiles
        .FromSql($"SELECT * FROM customer.\"Profiles\" WHERE \"CustomerId\" = {id} FOR UPDATE")
        .SingleOrDefaultAsync() ?? throw DomainError.NotFound("Unknown customer.");
}
