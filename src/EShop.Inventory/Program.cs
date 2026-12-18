using EShop.Inventory;
using EShop.Nexus;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args, ContentRootPath = AppContext.BaseDirectory
});
builder.AddEndpoint<StockDb>("Inventory");
builder.Services.AddScoped<Availability>();
var tools = builder.Services
    .AddMcpServer(o => o.ServerInstructions = "Availability is an observation, not a reservation. Desks are 140x70.")
    .WithTools<Availability>();
var settings = builder.AddEShopAuth(tools);
var host = builder.Build();
await host.Initialize<StockDb>("inventory");
var stock = host.MapGroup("/stock").RequireRole(settings, "Inventory.Read");
stock.MapGet("", (Availability query) => query.ListInventory());
stock.MapGet("/{sku}/{warehouseId}", (Availability query, string sku, string warehouseId) =>
    query.GetStockLevel(sku, warehouseId));
host.MapEShopMcp(settings);
await host.RunAsync();
