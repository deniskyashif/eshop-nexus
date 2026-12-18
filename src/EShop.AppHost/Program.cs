using Aspire.Hosting.ApplicationModel;

var builder = DistributedApplication.CreateBuilder(args);
var database = builder.AddPostgres("eshop-nexus-db").AddDatabase("eshop");

IResourceBuilder<ProjectResource> Service<T>(string name, int port) where T : IProjectMetadata, new() =>
    builder.AddProject<T>(name, launchProfileName: null)
        .WithHttpEndpoint(port: port, isProxied: false, name: "demo")
        .WithEnvironment("Urls", "http://localhost:" + port)
        .WithEnvironment("Demo__Auth", builder.Configuration["Demo:Auth"] ?? "Development")
        .WithHttpHealthCheck("/health", endpointName: "demo");

var inventory = Service<Projects.EShop_Inventory>("inventory", 5101)
    .WithReference(database)
    .WaitFor(database);
var fulfillment = Service<Projects.EShop_Fulfillment>("fulfillment", 5104)
    .WithEnvironment("HoldSeconds", builder.Configuration["Demo:HoldSeconds"] ?? "1800")
    .WithReference(database)
    .WaitFor(inventory);
var customer = Service<Projects.EShop_Customer>("customer", 5103)
    .WithReference(database)
    .WaitFor(database);
var orders = Service<Projects.EShop_Orders>("orders", 5102)
    .WithReference(database)
    .WaitFor(fulfillment);

var agent = Service<Projects.EShop_Orchestrator>("agent", 5100)
    .WithEnvironment("Llm__Backend", builder.Configuration["Llm:Backend"] ?? "Ollama")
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
