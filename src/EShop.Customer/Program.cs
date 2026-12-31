using EShop.Customer;
using EShop.Nexus;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args, ContentRootPath = AppContext.BaseDirectory
});
builder.AddEndpoint<CustomerDb>("Customer", messaging: false);
builder.Services.AddScoped<CustomerApi>();
var tools = builder.Services.AddMcpServer().WithTools<CustomerApi>();
var settings = builder.AddEShopAuth(tools);
var host = builder.Build();
await host.Initialize<CustomerDb>("customer");
var customers = host.MapGroup("/customers");
customers.MapGet("", (CustomerApi api) => api.ListCustomers()).RequireRole(settings, "Customer.Read");
customers.MapGet("/{id}", (CustomerApi api, string id) => api.GetCustomerProfile(id))
    .RequireRole(settings, "Customer.Read");
customers.MapPost("", (CustomerApi api, CustomerRequest request) => api.CreateCustomer(request.Name))
    .RequireRole(settings, "Customer.Write");
customers.MapPost("/{id}/loyalty", (CustomerApi api, string id, string orderId, PointsRequest request) =>
    api.AwardGoodwillPoints(id, request.Points, orderId)).RequireRole(settings, "Customer.Loyalty");
customers.MapPost("/{id}/interactions", (CustomerApi api, string id, InteractionRequest request) =>
    api.LogInteraction(id, request.Note)).RequireRole(settings, "Customer.Write");
host.MapEShopMcp(settings);
await host.RunAsync();

namespace EShop.Customer
{
    public sealed record CustomerRequest(string Name);
    public sealed record PointsRequest(int Points);
    public sealed record InteractionRequest(string Note);
}
