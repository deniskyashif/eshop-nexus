using System.Text;
using EShop.Orchestrator.Auth;
using EShop.Orchestrator.Guide;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace EShop.Orchestrator.Tools;

/// <summary>
/// Runs before every agent turn: selects the tools for the request and adds the guidance that belongs to them
/// (MCP server instructions, workflow guidance, playbooks). The agent itself has no tools or domain prompt,
/// so new servers, workflows and playbooks need no orchestrator code changes.
/// </summary>
public sealed class ToolContextProvider(ToolSelector selector, ToolRegistry registry, ToolPolicy policy,
    ToolAccessProvider? accessProvider = null, GuideTools? guide = null)
    // Read the whole conversation (not only the new input) so earlier tool calls keep their tools available.
    : AIContextProvider(provideInputMessageFilter: messages => messages)
{
    private (int Version, Dictionary<string, AITool> Tools)? agentTools;

    protected override async ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context,
        CancellationToken cancellationToken)
    {
        var access = accessProvider is null
            ? ToolAccess.Unrestricted
            : await accessProvider.GetAsync(cancellationToken);
        var messages = context.AIContext.Messages?.ToList() ?? [];
        var query = messages
            .LastOrDefault(
                m => m.Role == ChatRole.User && !string.IsNullOrWhiteSpace(m.Text))
            ?.Text ?? "";
        var recent = RecentToolCalls(messages);
        var selection = selector.Select(
            query,
            recent,
            tool => access.Allows(tool, registry));
        var denied = DeniedTools(access);

        // A playbook that needs a tool the user cannot use would only lead the agent halfway through a procedure.
        var blockedPlaybooks = selection.Playbooks
            .Select(playbook =>
                (
                    Playbook: playbook,
                    Missing: denied
                        .Where(d =>
                            playbook.Body.Contains(d.Tool.Name, StringComparison.Ordinal))
                        .SelectMany(d => d.Missing)
                        .Select(m => m.Role)
                        .Distinct()
                        .ToList()
                ))
            .Where(entry => entry.Missing.Count > 0)
            .ToList();
        selection = selection with
        {
            Playbooks = [..
                selection.Playbooks.Except(
                    blockedPlaybooks.Select(b => b.Playbook))]
        };

        var tools = AgentTools();

        // Learning mode: read-only Guide_ tools for everyone, offered when the request is about the system itself.
        var learning = guide is not null
            && (GuideTools.IsLearningRequest(query)
                || recent.Any(name => name.StartsWith(GuideTools.Prefix, StringComparison.Ordinal)));

        return new AIContext
        {
            Tools = [
                .. selection.Tools.Select(tool => tools[tool.Name]),
                .. learning ? guide!.Tools : []],
            Instructions = PermissionGuidance(access, denied, blockedPlaybooks)
                + Guidance(selection)
                + (learning ? GuideTools.Instructions : "")
        };
    }

    private List<(ToolDescriptor Tool, IReadOnlyList<RolePermission> Missing)> DeniedTools(ToolAccess access) =>
        !access.IsRestricted
            ? []
            : [.. registry.Tools
                .Where(policy.IsVisible)
                .Select(tool =>
                    (Tool: tool, Missing: access.MissingRoles(tool, registry)))
                .Where(entry => entry.Missing.Count > 0)];

    /// <summary>
    /// Tools the user may not use are not offered; list them (and the procedures that need them) so the agent
    /// can explain a refusal instead of guessing or working around it with other tools.
    /// </summary>
    private static string PermissionGuidance(ToolAccess access, List<(ToolDescriptor Tool, IReadOnlyList<RolePermission> Missing)> denied,
        List<(Playbook Playbook, List<string> Missing)> blockedPlaybooks)
    {
        if (!access.IsRestricted) return "";

        var text = new StringBuilder().AppendLine("## Permissions")
            .AppendLine($"The signed-in user is {access.UserName ?? "unknown"}.");
        if (denied.Count == 0)
            return text.AppendLine("They may use every tool offered.").ToString();

        text.AppendLine("The user is not authorized for the actions below, so their tools are not offered. If the user asks for one, " +
            "do not call any tool (not even to read first); reply right away that they do not have " +
            "permission for that action and name the missing role(s).");
        foreach (var (tool, missing) in denied)
            text.AppendLine(
                $"- {tool.Name}: {FirstSentence(tool.Description)} " +
                $"Missing: {string.Join(", ", missing.Select(m => m.Role))}.");
        foreach (var (playbook, missing) in blockedPlaybooks)
            text.AppendLine(
                $"- Procedure \"{playbook.Title}\" (keywords: {string.Join(", ", playbook.Keywords)}). " +
                $"Missing: {string.Join(", ", missing)}.");
        return text.ToString();
    }

    private static string FirstSentence(string text)
    {
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? text : text[..(end + 1)];
    }

    /// <summary>Tool names called, or awaiting approval, in the recent conversation.</summary>
    private static HashSet<string> RecentToolCalls(List<ChatMessage> messages) =>
        messages.TakeLast(20).SelectMany(m => m.Contents).Select(content => content switch
        {
            FunctionCallContent call => call.Name,
            ToolApprovalRequestContent { ToolCall: FunctionCallContent call } => call.Name,
            ToolApprovalResponseContent { ToolCall: FunctionCallContent call } => call.Name,
            _ => null
        }).OfType<string>().ToHashSet();

    private Dictionary<string, AITool> AgentTools()
    {
        var current = agentTools;
        if (current is { } cached && cached.Version == registry.Version)
            return cached.Tools;

        var version = registry.Version;
        var tools = registry.Tools.ToDictionary(tool => tool.Name, policy.ToAgentTool);
        agentTools = (version, tools);
        return tools;
    }

    public string Guidance(ToolSelection selection)
    {
        var text = new StringBuilder();
        var selected = selection.Tools.Select(tool => tool.Source).ToHashSet();

        var systems = registry.Sources.Where(source => selected.Contains(source.Name)).ToList();
        if (systems.Count > 0)
        {
            text.AppendLine("## Systems");
            foreach (var (name, instructions, _) in systems)
            {
                text.AppendLine($"### {name}").AppendLine($"Tools of this system are prefixed `{name}_`.");
                if (!string.IsNullOrWhiteSpace(instructions)) text.AppendLine(instructions.Trim());
            }
        }

        var workflows = selection.Tools.Where(tool => !string.IsNullOrWhiteSpace(tool.Guidance)).ToList();
        if (workflows.Count > 0)
        {
            text.AppendLine("## Workflows");
            foreach (var workflow in workflows)
                text.AppendLine($"### {workflow.Name}").AppendLine(workflow.Guidance!.Trim());
        }

        if (selection.Playbooks.Count > 0)
        {
            text.AppendLine("## Playbooks");
            foreach (var playbook in selection.Playbooks)
                text.AppendLine($"### {playbook.Title}").AppendLine(playbook.Body);
        }
        return text.ToString();
    }
}
