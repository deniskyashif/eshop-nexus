using EShop.Customer;
using EShop.Nexus;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args, ContentRootPath = AppContext.BaseDirectory
});
builder.AddEndpoint<CustomerDb>("Customer", messaging: false);
builder.Services.AddScoped<CustomerApi>();
// Created on first use, so that everything else works without a model.
builder.Services.AddSingleton<IChatClient>(_ => LlmSetup.Create(builder.Configuration).Client);
var tools = builder.Services
    .AddMcpServer(o => o.ServerInstructions = """
        Use InvestigateCustomerHistory to find out what a customer was told or promised before compensating them.
        """)
    .WithTools<CustomerApi>()
    .WithTools<HistoryApi>();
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
