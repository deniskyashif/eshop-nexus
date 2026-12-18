using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;

namespace EShop.Orchestrator;

/// <summary>Creates the chat client for the configured LLM backend (Ollama or Azure OpenAI).</summary>
public static class LlmSetup
{
    public static (IChatClient Client, string Description) Create(IConfiguration config)
    {
        var (endpoint, model, apiKey, backendName) = config["Llm:Backend"] switch
        {
            "Ollama" => (
                config["Llm:Ollama:Endpoint"]!,
                config["Llm:Ollama:Model"]!,
                "ollama",
                "Ollama model"),
            "Azure" => (
                RequireAzureSetting(config, "Endpoint").TrimEnd('/') + "/openai/v1/",
                RequireAzureSetting(config, "Deployment"),
                RequireAzureSetting(config, "ApiKey"),
                "Azure OpenAI deployment"),
            _ => throw new InvalidOperationException("Llm:Backend must be Ollama or Azure.")
        };

        var aiClient = new OpenAIClient(new ApiKeyCredential(apiKey), new OpenAIClientOptions
        {
            Endpoint = new Uri(endpoint),
            NetworkTimeout = NexusAgent.RequestTimeout
        });

        return (aiClient.GetChatClient(model).AsIChatClient(), $"{backendName}: {model}");
    }

    private static string RequireAzureSetting(IConfiguration config, string name) =>
        config[$"Llm:Azure:{name}"] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException(
                $"Llm:Azure:{name} is not set. Store it with: " +
                $"dotnet user-secrets set Llm:Azure:{name} <value> --project src/EShop.Orchestrator");
}
