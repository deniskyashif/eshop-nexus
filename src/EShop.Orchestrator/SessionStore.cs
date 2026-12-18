using System.Collections.Concurrent;
using EShop.Orchestrator.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace EShop.Orchestrator;

/// <summary>
/// One chat conversation: its MAF session (history) plus a gate that allows one request at a time.
/// <see cref="Owner"/> is the user who started it (null when auth is off); nobody else can use it.
/// </summary>
public sealed class ChatSession(string id, AgentSession agentSession, string? owner = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public string Id { get; } = id;
    public AgentSession AgentSession { get; } = agentSession;
    public string? Owner { get; } = owner;

    /// <summary>
    /// Approval-gated tool calls the agent proposed and the user has not yet approved or rejected, by request ID.
    /// Only touched inside <see cref="RunExclusiveAsync{T}"/>.
    /// </summary>
    public Dictionary<string, ToolApprovalRequestContent> PendingApprovals { get; } = [];

    /// <summary>Questions from paused workflows that the user has not answered yet, by input request ID.</summary>
    public Dictionary<string, PendingWorkflowInput> PendingInputs { get; } = [];

    /// <summary>Approvals that paused workflows asked for and the user has not decided yet, by request ID.</summary>
    public Dictionary<string, PendingWorkflowApproval> PendingWorkflowApprovals { get; } = [];

    /// <summary>
    /// Abandons every paused workflow of this session through its cancel tool. Paused workflows have made no changes,
    /// and runs nobody cancels expire on their server, so failures are ignored.
    /// </summary>
    public async Task CancelPausedWorkflowsAsync(ToolRegistry registry, CancellationToken cancellationToken)
    {
        var paused = PendingInputs.Select(p => (p.Key, p.Value.Workflow))
            .Concat(PendingWorkflowApprovals.Select(p => (p.Key, p.Value.Workflow))).ToList();
        PendingInputs.Clear();
        PendingWorkflowApprovals.Clear();
        foreach (var (requestId, workflow) in paused)
            await registry.CallAsync(workflow.Server, workflow.Continuation.Cancel,
                new Dictionary<string, object?> { ["runId"] = requestId }, cancellationToken);
    }

    /// <summary>
    /// Waits for exclusive access to the session, then runs <paramref name="work"/> with a token
    /// that is cancelled by the caller or after <see cref="NexusAgent.RequestTimeout"/>.
    /// MAF sessions are not safe for concurrent runs, so this gate is still required.
    /// </summary>
    public async Task<T> RunExclusiveAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(NexusAgent.RequestTimeout);

        await gate.WaitAsync(timeout.Token);
        try
        {
            return await work(timeout.Token);
        }
        finally
        {
            gate.Release();
        }
    }
}

/// <summary>A workflow tool whose run is paused, and the tools on its server that continue it.</summary>
public sealed record PausedWorkflow(string Tool, string Server, ToolContinuation Continuation);

/// <summary>A question a paused workflow tool asked the user.</summary>
public sealed record PendingWorkflowInput(PausedWorkflow Workflow, string Field, string Question, IReadOnlyList<string> Options);

/// <summary>A paused workflow waiting for the user to approve the change it is about to make.</summary>
public sealed record PendingWorkflowApproval(PausedWorkflow Workflow);

/// <summary>In-memory registry of chat sessions keyed by session ID, all backed by one shared agent.</summary>
public sealed class SessionStore(AIAgent agent, ToolRegistry registry)
{
    private readonly ConcurrentDictionary<string, ChatSession> sessions = new();

    public AIAgent Agent { get; } = agent;

    public async Task<ChatSession> CreateAsync(string? owner, CancellationToken cancellationToken)
    {
        var session = new ChatSession(Guid.NewGuid().ToString("N"), await Agent.CreateSessionAsync(cancellationToken), owner);
        sessions[session.Id] = session;
        return session;
    }

    /// <summary>Finds a session of <paramref name="owner"/>; sessions of other users are reported as missing.</summary>
    public bool TryGet(string id, string? owner, out ChatSession session) =>
        sessions.TryGetValue(id, out session!) && session.Owner == owner;

    /// <summary>Removes the session and cancels its paused workflows, as the requesting user (their servers check the owner).</summary>
    public async Task<bool> RemoveAsync(string id, string? owner, CancellationToken cancellationToken)
    {
        if (!TryGet(id, owner, out var session) || !sessions.TryRemove(KeyValuePair.Create(id, session)))
            return false;
        await session.RunExclusiveAsync(
            async ct =>
            {
                await session.CancelPausedWorkflowsAsync(registry, ct);
                return true;
            },
            cancellationToken);
        return true;
    }
}
