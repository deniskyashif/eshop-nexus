using Microsoft.Extensions.AI;

namespace EShop.Orchestrator.Tools;

public enum ApprovalMode
{
    /// <summary>Only tools configured to need approval (workflows ask for approval themselves).</summary>
    Declared,
    /// <summary>Additionally every tool whose MCP annotations mark it destructive.</summary>
    Destructive,
    /// <summary>Additionally every tool that is not annotated read-only.</summary>
    Mutating
}

/// <summary>Per-tool overrides from <c>Tools:Policies:{toolName}</c>.</summary>
public sealed class ToolPolicyOverride
{
    /// <summary>False hides the tool from the agent; workflows on its server can still use it.</summary>
    public bool? Visible { get; set; }
    public bool? RequiresApproval { get; set; }
}

/// <summary>
/// Decides which tools the agent may see and which need user approval, from tool metadata
/// (MCP annotations and <c>_meta</c>) plus configuration. Contains no tool-specific code.
/// </summary>
public sealed class ToolPolicy
{
    private readonly ApprovalMode approval;
    private readonly Dictionary<string, ToolPolicyOverride> overrides;

    public ToolPolicy(IConfiguration config)
    {
        approval = config.GetValue("Tools:Approval", ApprovalMode.Declared);
        overrides = config.GetSection("Tools:Policies").Get<Dictionary<string, ToolPolicyOverride>>() ?? [];
    }

    /// <summary>User-only tools (workflow continuations) are never visible: the model must not answer or approve for the user.</summary>
    public bool IsVisible(ToolDescriptor tool) => !tool.UserOnly && (Override(tool)?.Visible ?? true);

    /// <summary>
    /// Tools with a <see cref="ToolDescriptor.Continuation"/> ask for approval themselves, once the change is fully
    /// resolved, so the approval mode does not gate them upfront; a per-tool override still can.
    /// </summary>
    public bool RequiresApproval(ToolDescriptor tool) => Override(tool)?.RequiresApproval ?? (tool.Continuation is null && approval switch
    {
        ApprovalMode.Destructive => tool.Destructive,
        ApprovalMode.Mutating => !tool.ReadOnly,
        _ => false
    });

    /// <summary>The tool as handed to the agent: approval-gated when required.</summary>
    public AITool ToAgentTool(ToolDescriptor tool) =>
        RequiresApproval(tool) ? new ApprovalRequiredAIFunction(tool.Function) : tool.Function;

    private ToolPolicyOverride? Override(ToolDescriptor tool) => overrides.GetValueOrDefault(tool.Name);
}
