using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

// The orchestrator loads its own settings; they are read here too, to report missing LLM settings early.
using var orchestratorSettings = new ConfigurationManager();
if (builder.ExecutionContext.IsRunMode)
    orchestratorSettings
        .AddJsonFile(Path.Combine(builder.AppHostDirectory, "../EShop.Orchestrator/appsettings.json"))
        .AddUserSecrets("958d4334-6a94-42bb-927e-807e901e66ee");
string? Setting(string key) =>
    builder.Configuration[key] is { Length: > 0 } value ? value : orchestratorSettings[key];

var authMode = Setting("Demo:Auth") ?? "Development";
if (builder.ExecutionContext.IsRunMode)
{
    string[] requiredLlmSettings = ["Llm:Model", "Llm:ApiKey"];
    var missing = requiredLlmSettings
        .Where(key => string.IsNullOrWhiteSpace(Setting(key)))
        .ToList();
    if (missing.Count > 0)
        throw new InvalidOperationException(
            $"Missing {string.Join(", ", missing)}. Set them with " +
            "'dotnet user-secrets set <key> <value> --project src/EShop.Orchestrator'.");
}

var postgres = builder.AddPostgres("eshop-nexus-db")
    .WithLifetime(ContainerLifetime.Session);
var database = postgres.AddDatabase("eshop");
var rabbitmq = builder.AddRabbitMQ("rabbitmq")
    .WithManagementPlugin()
    .WithLifetime(ContainerLifetime.Session);

IResourceBuilder<Aspire.Hosting.Dotnet.DotnetProjectResource> Service(string name, string project, int port) =>
    builder.AddDotnetProject(name, $"../{project}/{project}.csproj")
        .WithHttpEndpoint(port: port, isProxied: false, name: "demo")
        .WithEnvironment("ASPNETCORE_URLS", "http://localhost:" + port)
        // User secrets are only loaded in Development, and there are no launch settings to select it.
        .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
        .WithEnvironment("Demo__Auth", authMode)
        .WithHttpHealthCheck("/health", endpointName: "demo");

var inventory = Service("inventory", "EShop.Inventory", 5101)
    .WithReference(database)
    .WithReference(rabbitmq)
    .WaitFor(database)
    .WaitFor(rabbitmq);
var fulfillment = Service("fulfillment", "EShop.Fulfillment", 5104)
    .WithEnvironment("HoldSeconds", builder.Configuration["Demo:HoldSeconds"] ?? "1800")
    .WithReference(database)
    .WithReference(rabbitmq)
    .WaitFor(database)
    .WaitFor(rabbitmq)
    .WaitFor(inventory);
var customer = Service("customer", "EShop.Customer", 5103)
    .WithReference(database)
    .WaitFor(database);
var orders = Service("orders", "EShop.Orders", 5102)
    .WithReference(database)
    .WithReference(rabbitmq)
    .WaitFor(database)
    .WaitFor(rabbitmq)
    .WaitFor(fulfillment);

var orchestrator = Service(
    "orchestrator",
    "EShop.Orchestrator",
    5100)
    .WithReference(database)
    .WithReference(rabbitmq)
    .WaitFor(database)
    .WaitFor(rabbitmq)
    .WithEnvironment("Fulfillment__BaseUrl", ReferenceExpression.Create($"{fulfillment.GetEndpoint("demo")}"));
// NServiceBus assumes the management API is on port 15672, but Aspire publishes it on a dynamic host port.
foreach (var service in new[] { inventory, fulfillment, orders, orchestrator })
    service.WithEnvironment("RabbitMQ__ManagementUrl", rabbitmq.GetEndpoint("management"));
foreach (var (key, value) in builder.Configuration.GetSection("Tools").AsEnumerable())
{
    if (value is not null)
        orchestrator.WithEnvironment(key.Replace(":", "__"), value);
}

if (builder.ExecutionContext.IsPublishMode)
{
    var endpoint = builder.AddParameter("llm-endpoint", "https://api.openai.com/v1", publishValueAsDefault: true);
    var model = builder.AddParameter("llm-model");
    var apiKey = builder.AddParameter("llm-api-key", secret: true);
    foreach (var service in new[] { orchestrator, customer })
        service
            .WithEnvironment("Llm__Endpoint", endpoint)
            .WithEnvironment("Llm__Model", model)
            .WithEnvironment("Llm__ApiKey", apiKey);
}
else
{
    // Customer runs an agent of its own, so it gets the orchestrator's settings, user secrets included.
    foreach (var name in new[] { "Endpoint", "Model", "ApiKey" })
    {
        if (Setting($"Llm:{name}") is not { Length: > 0 } value)
            continue;
        orchestrator.WithEnvironment($"Llm__{name}", value);
        customer.WithEnvironment($"Llm__{name}", value);
    }
}

foreach (var service in new[] { orders, inventory, customer, fulfillment })
{
    var name = service.Resource.Name;
    var key = char.ToUpperInvariant(name[0]) + name[1..];
    orchestrator
        .WithEnvironment(
            $"Mcp__{key}",
            ReferenceExpression.Create($"{service.GetEndpoint("demo")}/mcp"))
        .WaitFor(service);
}

if (builder.Configuration["Demo:NoUi"] != "true")
{
    builder
        .AddJavaScriptApp("workbench", "../chat-client")
        .WithRunScript("start")
        .WithEnvironment(
            "ORCHESTRATOR_URL",
            ReferenceExpression.Create($"{orchestrator.GetEndpoint("demo")}"))
        .WithHttpEndpoint(port: 4200, isProxied: false, name: "web")
        .WaitFor(orchestrator);
}

builder.Build().Run();
