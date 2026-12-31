using EShop.Fulfillment;
using EShop.Nexus;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.AddEndpoint<FulfillmentDb>("Fulfillment");
builder.Services.AddScoped<FulfillmentApi>();
var tools = builder.Services
    .AddMcpServer(o => o.ServerInstructions = """
        Check GetStatus after submitting an order. Estimates do not hold stock. Extra shipping over EUR 20
        requires a manager's decision in the work inbox. The model cannot make this decision.
        """)
    .WithTools<FulfillmentApi>();
var auth = builder.AddEShopAuth(tools);
var app = builder.Build();
await app.Initialize<FulfillmentDb>("fulfillment");
app.MapEShopMcp(auth);
app.MapGet("/status/{orderId}", (string orderId, FulfillmentApi api) => api.GetStatus(orderId))
    .RequireRole(auth, "Fulfillment.Read");
app.MapGet("/pending-approvals", (FulfillmentApi api) => api.ListPendingApprovals())
    .RequireRole(auth, "Fulfillment.Approve");
app.MapPost("/shipping-offers/{offerId:guid}/approve", (Guid offerId, FulfillmentApi api) =>
    api.DecideShippingExpense(offerId, true))
    .RequireRole(auth, "Fulfillment.Approve");
app.MapPost("/shipping-offers/{offerId:guid}/decline", (Guid offerId, FulfillmentApi api) =>
    api.DecideShippingExpense(offerId, false))
    .RequireRole(auth, "Fulfillment.Approve");
await app.RunAsync();
