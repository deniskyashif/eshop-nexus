using Aspire.Hosting.ApplicationModel;

var builder = DistributedApplication.CreateBuilder(args);
var database = builder.AddPostgres("eshop-nexus-db").AddDatabase("eshop");

IResourceBuilder<Aspire.Hosting.Dotnet.DotnetProjectResource> Service(string name, string project, int port) =>
    builder.AddDotnetProject(name, $"../{project}/{project}.csproj")
        .WithHttpEndpoint(port: port, isProxied: false, name: "demo")
        .WithEnvironment("Urls", "http://localhost:" + port)
        // User secrets are only loaded in Development, and there are no launch settings to select it.
        .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
        .WithEnvironment("Demo__Auth", builder.Configuration["Demo:Auth"] ?? "Development")
        .WithHttpHealthCheck("/health", endpointName: "demo");

var inventory = Service("inventory", "EShop.Inventory", 5101)
    .WithReference(database)
    .WaitFor(database);
var fulfillment = Service("fulfillment", "EShop.Fulfillment", 5104)
    .WithEnvironment("HoldSeconds", builder.Configuration["Demo:HoldSeconds"] ?? "1800")
    .WithReference(database)
    .WaitFor(inventory);
var customer = Service("customer", "EShop.Customer", 5103)
    .WithReference(database)
    .WaitFor(database);
var orders = Service("orders", "EShop.Orders", 5102)
    .WithReference(database)
    .WaitFor(fulfillment);

var agent = Service("agent", "EShop.Orchestrator", 5100)
    .WithEnvironment("Llm__Backend", builder.Configuration["Llm:Backend"] ?? "Azure")
    .WithEnvironment("Agent__Skills", "Skills")
    .WithEnvironment("Guide__Enabled", "false")
    .WithEnvironment("Auth__Development__Users__bob__Roles__1", "Orders.Place")
    .WithEnvironment("Tools__Policies__Orders_ShipOrder__RequiresApproval", "true")
    .WithEnvironment("Tools__Policies__Orders_PlaceOrder__RequiresApproval", "true")
    .WithEnvironment("Tools__Policies__Orders_RequestReplacement__RequiresApproval", "true")
    .WithEnvironment("Tools__Policies__Orders_CancelOrder__RequiresApproval", "true")
    .WithEnvironment("Tools__Policies__Customer_AwardGoodwillPoints__RequiresApproval", "true");
foreach (var service in new[] { orders, inventory, customer, fulfillment })
{
    var name = service.Resource.Name;
    var key = char.ToUpperInvariant(name[0]) + name[1..];
    agent.WithEnvironment($"Mcp__{key}", ReferenceExpression.Create($"{service.GetEndpoint("demo")}/mcp"))
        .WaitFor(service);
}

if (builder.Configuration["Demo:NoUi"] != "true")
{
    builder.AddJavaScriptApp("chat", "../chat-client")
        .WithRunScript("start")
        .WithHttpEndpoint(port: 4200, isProxied: false)
        .WaitFor(agent);
}

builder.Build().Run();
