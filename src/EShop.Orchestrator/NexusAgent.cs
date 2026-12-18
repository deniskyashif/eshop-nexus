using EShop.Orchestrator.Auth;
using EShop.Orchestrator.Guide;
using EShop.Orchestrator.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace EShop.Orchestrator;

/// <summary>
/// Builds the eShop.Nexus agent: a MAF <see cref="ChatClientAgent"/> with only generic instructions.
/// Tools and domain guidance are added per turn by <see cref="ToolContextProvider"/>.
/// One agent instance is shared; per-conversation history lives in each <see cref="AgentSession"/>.
/// </summary>
public static class NexusAgent
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(5);
    public const string FailureNote = "Earlier successful tool calls remain applied. Inspect service state before retrying.";

    private const string Instructions = """
        You are the eShop.Nexus agent. You connect the user to business systems through the provided tools.
        Use tools when the user's request needs them. For greetings or requests that do not need a tool,
        respond normally without calling tools.
        Tool names are prefixed with the system that owns them, e.g. Orders_GetOrderDetails.
        Follow the system guidance, workflow guidance and playbooks below when they apply.
        Never fabricate tool results, IDs, quantities, balances, or successful actions.
        Never guess required identifiers; ask the user when one is missing.
        Use earlier messages to understand follow-up requests. For current business state
        or new mutations, read fresh tool results rather than relying on earlier snapshots.
        You may explain earlier verified results without another tool call.
        Requests to view or review state are read-only: do not perform mutations or log interactions for them.
        Emit only one tool call per response, then wait for its result before deciding the next call.
        Some tools run complete workflows and require the user's approval; if the user declines, nothing was changed.
        Report workflow outcomes faithfully and do not retry them.
        Accepted or pending means work has started, not that it has completed. Report each outcome separately.
        A tool confirmation never substitutes for a business decision in the work inbox.
        Act only within the signed-in user's permissions. If a tool result starts with "Forbidden:", or the user asks for
        an action listed under Permissions, tell the user plainly that they do not have permission for it and name the
        missing role. Do not retry it and do not work around it with other tools.
        Do not retry mutations. If any tool call fails or returns an error, stop calling tools and report
        the failure, noting that earlier successful changes remain applied;
        never claim an action succeeded if the relevant tool did not succeed.
        /no_think
        """;

    /// <summary>
    /// Wires the agent to the tool catalog using the <c>Tools:Selection</c> and <c>Agent:Playbooks</c> settings.
    /// </summary>
    public static AIAgent Create(IChatClient chatClient, IConfiguration config, ToolRegistry registry, ILoggerFactory loggerFactory,
        ToolAccessProvider? access = null, GuideTools? guide = null)
    {
        var policy = new ToolPolicy(config);
        var selection = config.GetSection("Tools:Selection").Get<ToolSelectionOptions>() ?? new();
        var playbooks = config["Agent:Skills"] is { } skills
            ? Playbook.LoadSkills(Path.Combine(AppContext.BaseDirectory, skills))
            : Playbook.LoadDirectory(Path.Combine(AppContext.BaseDirectory, config["Agent:Playbooks"] ?? "Playbooks"));
        var provider = new ToolContextProvider(
            new ToolSelector(registry, policy, playbooks, selection),
            registry,
            policy,
            access,
            guide);

        return new ChatClientAgent(
            chatClient.AsBuilder().UseLogging(loggerFactory).Build(),
            new ChatClientAgentOptions
            {
                Name = "eShop.Nexus",
                ChatOptions = new ChatOptions
                {
                    Instructions = Instructions,
                    AllowMultipleToolCalls = false,
                    Temperature = 0,
                    Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None },
                    MaxOutputTokens = 2048
                },
                AIContextProviders = [provider]
            },
            loggerFactory);
    }
}
