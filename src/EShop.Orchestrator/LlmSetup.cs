using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using System.ClientModel;

#pragma warning disable OPENAI001 // The Responses API is still marked experimental in the OpenAI SDK.

namespace EShop.Orchestrator;

/// <summary>Creates the chat client for OpenAI or Azure OpenAI, both through the Responses API.</summary>
public static class LlmSetup
{
    public static (IChatClient Client, string Description) Create(IConfiguration config)
    {
        var endpoint = config["Llm:Endpoint"] is { Length: > 0 } url ? url : "https://api.openai.com/v1";
        var model = Require(config, "Model");
        var aiClient = new OpenAIClient(
            new ApiKeyCredential(Require(config, "ApiKey")),
            new OpenAIClientOptions
            {
                Endpoint = new Uri(endpoint),
                NetworkTimeout = NexusAgent.RequestTimeout
            });

        // GPT-6.2 accepts function tools only on the Responses API, and rejects reasoning effort "none".
        var client = aiClient
            .GetResponsesClient()
            .AsIChatClient(model)
            .AsBuilder()
            .ConfigureOptions(options =>
            {
                options.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low };
                // History stays in our session store, so reasoning has to travel with it.
                options.RawRepresentationFactory = _ => new CreateResponseOptions
                {
                    StoredOutputEnabled = false,
                    IncludedProperties = { IncludedResponseProperty.ReasoningEncryptedContent }
                };
            })
            .Build();

        return (client, $"Model: {model}");
    }

    private static string Require(IConfiguration config, string name) =>
        config[$"Llm:{name}"] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException(
                $"Set Llm:{name} in EShop.Orchestrator user secrets or export Llm__{name} before starting Aspire.");
}
