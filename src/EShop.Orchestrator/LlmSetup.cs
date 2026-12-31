using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using System.ClientModel;

#pragma warning disable OPENAI001 // The Responses API is still marked experimental in the OpenAI SDK.

namespace EShop.Orchestrator;

/// <summary>Creates the chat client for the configured LLM backend (Ollama, OpenAI-compatible or Azure OpenAI).</summary>
public static class LlmSetup
{
    public static (IChatClient Client, string Description) Create(IConfiguration config)
    {
        var backend = config["Llm:Backend"];
        // OpenAI itself is used through the Responses API; compatible servers generally offer only Chat Completions.
        var compatibleEndpoint = config["Llm:OpenAI:Endpoint"] is { Length: > 0 } url ? url : null;
        var (endpoint, model, apiKey, backendName) = backend switch
        {
            "Ollama" => (
                Require(config, "Ollama:Endpoint"),
                Require(config, "Ollama:Model"),
                "ollama",
                "Ollama model"),
            "OpenAI" => (
                compatibleEndpoint ?? "https://api.openai.com/v1",
                Require(config, "OpenAI:Model"),
                compatibleEndpoint is null
                    ? Require(config, "OpenAI:ApiKey")
                    : config["Llm:OpenAI:ApiKey"] is { Length: > 0 } key ? key : "unused",
                compatibleEndpoint is null ? "OpenAI model" : "OpenAI-compatible model"),
            "Azure" => (
                Require(config, "Azure:Endpoint").TrimEnd('/') + "/openai/v1/",
                Require(config, "Azure:Deployment"),
                Require(config, "Azure:ApiKey"),
                "Azure OpenAI deployment"),
            _ => throw new InvalidOperationException("Llm:Backend must be Ollama, OpenAI or Azure.")
        };

        var aiClient = new OpenAIClient(new ApiKeyCredential(apiKey), new OpenAIClientOptions
        {
            Endpoint = new Uri(endpoint),
            NetworkTimeout = NexusAgent.RequestTimeout
        });

        var client = backend == "Azure" || (backend == "OpenAI" && compatibleEndpoint is null)
            ? CreateResponsesClient(aiClient, model)
            : aiClient.GetChatClient(model).AsIChatClient();

        // Not every compatible server accepts a reasoning effort, so leave it to the server's default.
        if (backend == "OpenAI" && compatibleEndpoint is not null)
            client = client
                .AsBuilder()
                .ConfigureOptions(options => options.Reasoning = null)
                .Build();

        return (client, $"{backendName}: {model}");
    }

    // GPT-6.2 accepts function tools only on the Responses API, and rejects reasoning effort "none".
    private static IChatClient CreateResponsesClient(OpenAIClient aiClient, string model) =>
        aiClient
            .GetResponsesClient()
            .AsIChatClient(model)
            .AsBuilder()
            .ConfigureOptions(options =>
            {
                options.Temperature = null;
                options.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low };
                // History stays in our session store, so reasoning has to travel with it.
                options.RawRepresentationFactory = _ => new CreateResponseOptions
                {
                    StoredOutputEnabled = false,
                    IncludedProperties = { IncludedResponseProperty.ReasoningEncryptedContent }
                };
            })
            .Build();

    private static string Require(IConfiguration config, string name) =>
        config[$"Llm:{name}"] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException(
                $"Set Llm:{name} in EShop.Orchestrator user secrets or export Llm__{name.Replace(":", "__")} " +
                "before starting Aspire.");
}
