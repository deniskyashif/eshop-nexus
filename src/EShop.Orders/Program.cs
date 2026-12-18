using EShop.Nexus;
using EShop.Orders;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args, ContentRootPath = AppContext.BaseDirectory
});
await OrderApplication.Run(builder);

namespace EShop.Orders
{
    public sealed record CreateOrderRequest(string CustomerId, string Sku, int Quantity, string WarehouseId);
}
