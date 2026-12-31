using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Npgsql;
using NpgsqlTypes;
using EShop.Orchestrator.Tools;

namespace EShop.Orchestrator;

/// <summary>One conversation. Its mutable state is persisted by <see cref="SessionStore"/> after each turn.</summary>
public sealed class ChatSession(
    string id,
    string? owner,
    AgentSession agentSession,
    SessionStore store)
{
    public const string InvestigationOnlyStateKey = "eshop.nexus/investigationOnly";

    public string Id { get; } = id;
    public AgentSession AgentSession { get; private set; } = agentSession;
    public string? Owner { get; } = owner;

    /// <summary>Tool calls awaiting confirmation, keyed by their one-time request ID.</summary>
    public Dictionary<string, ToolApprovalRequestContent> PendingApprovals { get; } = [];

    /// <summary>Pending approvals the user already confirmed, in a turn that did not finish.</summary>
    public HashSet<string> ConsumedApprovals { get; } = [];

    internal Guid LeaseId { get; set; }

    /// <summary>Questions from paused workflows awaiting an answer.</summary>
    public Dictionary<string, PendingWorkflowInput> PendingInputs { get; } = [];

    /// <summary>Business workflow approvals awaiting the user's decision.</summary>
    public Dictionary<string, PendingWorkflowApproval> PendingWorkflowApprovals { get; } = [];

    /// <summary>Abandons paused workflow runs through their owner server when this chat is deleted.</summary>
    public async Task CancelPausedWorkflowsAsync(ToolRegistry registry, CancellationToken cancellationToken)
    {
        var paused = PendingInputs.Select(p => (p.Key, p.Value.Workflow))
            .Concat(PendingWorkflowApprovals.Select(p => (p.Key, p.Value.Workflow)))
            .ToList();
        PendingInputs.Clear();
        PendingWorkflowApprovals.Clear();
        foreach (var (requestId, workflow) in paused)
        {
            await registry.CallAsync(
                workflow.Server,
                workflow.Continuation.Cancel,
                new Dictionary<string, object?> { ["runId"] = requestId },
                cancellationToken);
        }
    }

    /// <summary>Serializes access across requests and orchestrator instances, then saves the resulting state.</summary>
    public async Task<T> RunExclusiveAsync<T>(
        Func<CancellationToken, Task<T>> work,
        CancellationToken cancellationToken) =>
        await store.RunExclusiveAsync(
            this,
            work,
            cancellationToken);

    /// <summary>Saves the state during a turn, e.g. to record a decision before acting on it.</summary>
    public Task CheckpointAsync(CancellationToken cancellationToken) => store.CheckpointAsync(this, cancellationToken);

    internal void Restore(AgentSession agentSession, PersistedSession state)
    {
        AgentSession = agentSession;
        PendingApprovals.Clear();
        ConsumedApprovals.Clear();
        foreach (var pending in state.PendingApprovals)
        {
            if (pending.Consumed)
                ConsumedApprovals.Add(pending.RequestId);
            var call = new FunctionCallContent(
                pending.CallId,
                pending.Name,
                pending.Arguments ?? new Dictionary<string, object?>());
            PendingApprovals[pending.RequestId] = new ToolApprovalRequestContent(pending.RequestId, call);
        }

        PendingInputs.Clear();
        foreach (var (id, value) in state.PendingInputs)
            PendingInputs[id] = value;

        PendingWorkflowApprovals.Clear();
        foreach (var (id, value) in state.PendingWorkflowApprovals)
            PendingWorkflowApprovals[id] = value;
    }

    internal async Task<PersistedSession> CaptureAsync(AIAgent agent, CancellationToken cancellationToken)
    {
        var serializedAgent = await agent.SerializeSessionAsync(AgentSession, cancellationToken: cancellationToken);
        var approvals = PendingApprovals.Select(pair =>
        {
            var call = pair.Value.ToolCall as FunctionCallContent;
            return new PersistedToolApproval(
                pair.Key,
                call?.CallId ?? "",
                call?.Name ?? "tool",
                call?.Arguments,
                ConsumedApprovals.Contains(pair.Key));
        }).ToArray();

        return new PersistedSession(
            serializedAgent,
            approvals,
            new Dictionary<string, PendingWorkflowInput>(PendingInputs),
            new Dictionary<string, PendingWorkflowApproval>(PendingWorkflowApprovals));
    }
}

/// <summary>A workflow tool run that can be continued by user input, approval, or cancellation.</summary>
public sealed record PausedWorkflow(string Tool, string Server, ToolContinuation Continuation);

public sealed record PendingWorkflowInput(
    PausedWorkflow Workflow,
    string Field,
    string Question,
    IReadOnlyList<string> Options);

public sealed record PendingWorkflowApproval(PausedWorkflow Workflow);

internal sealed record PersistedToolApproval(
    string RequestId,
    string CallId,
    string Name,
    IDictionary<string, object?>? Arguments,
    bool Consumed = false);

internal sealed record PersistedSession(
    JsonElement Agent,
    IReadOnlyList<PersistedToolApproval> PendingApprovals,
    IReadOnlyDictionary<string, PendingWorkflowInput> PendingInputs,
    IReadOnlyDictionary<string, PendingWorkflowApproval> PendingWorkflowApprovals);

/// <summary>PostgreSQL-backed, owner-scoped sessions with a cross-instance database lease.</summary>
public sealed class SessionStore
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string connectionString;
    private readonly AIAgent agent;
    private readonly ToolRegistry registry;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new();

    public SessionStore(string connectionString, AIAgent agent, ToolRegistry registry)
    {
        this.connectionString = connectionString;
        this.agent = agent;
        this.registry = registry;
    }

    public AIAgent Agent => agent;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        // json, not jsonb: jsonb reorders properties, and MAF needs "$type" first when reading session state.
        await using var command = new NpgsqlCommand("""
            CREATE SCHEMA IF NOT EXISTS orchestrator;
            CREATE TABLE IF NOT EXISTS orchestrator.chat_sessions (
                session_id text PRIMARY KEY,
                owner_id text NULL,
                state json NOT NULL,
                lease_id uuid NULL,
                lease_expires_at timestamptz NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                updated_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE INDEX IF NOT EXISTS ix_chat_sessions_owner_updated
                ON orchestrator.chat_sessions (owner_id, updated_at DESC);
            """, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ChatSession> CreateAsync(string? owner, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var session = new ChatSession(id, owner, await agent.CreateSessionAsync(cancellationToken), this);
        var state = await session.CaptureAsync(agent, cancellationToken);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO orchestrator.chat_sessions (session_id, owner_id, state)
            VALUES (@sessionId, @ownerId, @state)
            """, connection);
        command.Parameters.AddWithValue("sessionId", id);
        command.Parameters.AddWithValue("ownerId", (object?)owner ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "state",
            NpgsqlDbType.Json,
            JsonSerializer.Serialize(state, JsonOptions));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return session;
    }

    public async Task<ChatSession?> GetAsync(string id, string? owner, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT state
            FROM orchestrator.chat_sessions
            WHERE session_id = @sessionId AND owner_id IS NOT DISTINCT FROM @ownerId
            """, connection);
        command.Parameters.AddWithValue("sessionId", id);
        command.Parameters.AddWithValue("ownerId", (object?)owner ?? DBNull.Value);
        var raw = await command.ExecuteScalarAsync(cancellationToken);
        if (raw is not string json)
            return null;

        var state = JsonSerializer.Deserialize<PersistedSession>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Session '{id}' has invalid persisted state.");
        var agentSession = await agent.DeserializeSessionAsync(
            state.Agent,
            cancellationToken: cancellationToken);
        var session = new ChatSession(id, owner, agentSession, this);
        session.Restore(session.AgentSession, state);
        return session;
    }

    public async Task<T> RunExclusiveAsync<T>(
        ChatSession session,
        Func<CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        var gate = Gates.GetOrAdd(session.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(timeout.Token);
        var leaseId = Guid.NewGuid();
        var acquired = false;
        try
        {
            await AcquireLeaseAsync(session, leaseId, timeout.Token);
            acquired = true;
            session.LeaseId = leaseId;
            var state = await ReadStateAsync(session.Id, timeout.Token);
            if (state is null)
                throw new InvalidOperationException($"Session '{session.Id}' no longer exists.");
            session.Restore(
                await agent.DeserializeSessionAsync(state.Agent, cancellationToken: timeout.Token),
                state);

            return await work(timeout.Token);
        }
        finally
        {
            try
            {
                if (acquired)
                {
                    try
                    {
                        using var saveTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        var state = await session.CaptureAsync(agent, saveTimeout.Token);
                        await SaveAndReleaseAsync(session.Id, leaseId, state, saveTimeout.Token);
                    }
                    catch
                    {
                        await ReleaseLeaseAsync(session.Id, leaseId, CancellationToken.None);
                        throw;
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }

    internal async Task CheckpointAsync(ChatSession session, CancellationToken cancellationToken)
    {
        var state = await session.CaptureAsync(agent, cancellationToken);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE orchestrator.chat_sessions
            SET state = @state, updated_at = now()
            WHERE session_id = @sessionId AND lease_id = @leaseId
            """, connection);
        command.Parameters.AddWithValue(
            "state",
            NpgsqlDbType.Json,
            JsonSerializer.Serialize(state, JsonOptions));
        command.Parameters.AddWithValue("sessionId", session.Id);
        command.Parameters.AddWithValue("leaseId", session.LeaseId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("The session lease expired before the decision could be saved.");
    }

    private async Task AcquireLeaseAsync(ChatSession session, Guid leaseId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE orchestrator.chat_sessions
            SET lease_id = @leaseId, lease_expires_at = now() + @leaseDuration
            WHERE session_id = @sessionId
              AND owner_id IS NOT DISTINCT FROM @ownerId
              AND (lease_id IS NULL OR lease_expires_at < now())
            RETURNING session_id
            """, connection);
        command.Parameters.AddWithValue("leaseId", leaseId);
        command.Parameters.AddWithValue("leaseDuration", LeaseDuration);
        command.Parameters.AddWithValue("sessionId", session.Id);
        command.Parameters.AddWithValue("ownerId", (object?)session.Owner ?? DBNull.Value);
        while (await command.ExecuteScalarAsync(cancellationToken) is null)
        {
            await using var exists = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM orchestrator.chat_sessions
                    WHERE session_id = @sessionId AND owner_id IS NOT DISTINCT FROM @ownerId)
                """, connection);
            exists.Parameters.AddWithValue("sessionId", session.Id);
            exists.Parameters.AddWithValue("ownerId", (object?)session.Owner ?? DBNull.Value);
            if (await exists.ExecuteScalarAsync(cancellationToken) is not true)
                throw new InvalidOperationException($"Session '{session.Id}' no longer exists.");
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }

    private async Task<PersistedSession?> ReadStateAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT state
            FROM orchestrator.chat_sessions
            WHERE session_id = @sessionId
            """, connection);
        command.Parameters.AddWithValue("sessionId", id);
        var raw = await command.ExecuteScalarAsync(cancellationToken);
        return raw is string json ? JsonSerializer.Deserialize<PersistedSession>(json, JsonOptions) : null;
    }

    private async Task SaveAndReleaseAsync(
        string id,
        Guid leaseId,
        PersistedSession state,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE orchestrator.chat_sessions
            SET state = @state, lease_id = NULL, lease_expires_at = NULL, updated_at = now()
            WHERE session_id = @sessionId AND lease_id = @leaseId
            """, connection);
        command.Parameters.AddWithValue(
            "state",
            NpgsqlDbType.Json,
            JsonSerializer.Serialize(state, JsonOptions));
        command.Parameters.AddWithValue("sessionId", id);
        command.Parameters.AddWithValue("leaseId", leaseId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("The session lease expired before the turn could be saved.");
    }

    private async Task ReleaseLeaseAsync(string id, Guid leaseId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE orchestrator.chat_sessions
            SET lease_id = NULL, lease_expires_at = NULL
            WHERE session_id = @sessionId AND lease_id = @leaseId
            """, connection);
        command.Parameters.AddWithValue("sessionId", id);
        command.Parameters.AddWithValue("leaseId", leaseId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> RemoveAsync(string id, string? owner, CancellationToken cancellationToken)
    {
        var session = await GetAsync(id, owner, cancellationToken);
        if (session is null)
            return false;

        var leaseId = Guid.NewGuid();
        await AcquireLeaseAsync(session, leaseId, cancellationToken);
        try
        {
            var state = await ReadStateAsync(id, cancellationToken);
            if (state is null)
                return false;
            session.Restore(
                await agent.DeserializeSessionAsync(state.Agent, cancellationToken: cancellationToken),
                state);
            await session.CancelPausedWorkflowsAsync(registry, cancellationToken);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                DELETE FROM orchestrator.chat_sessions
                WHERE session_id = @sessionId
                  AND owner_id IS NOT DISTINCT FROM @ownerId
                  AND lease_id = @leaseId
                """, connection);
            command.Parameters.AddWithValue("sessionId", id);
            command.Parameters.AddWithValue("ownerId", (object?)owner ?? DBNull.Value);
            command.Parameters.AddWithValue("leaseId", leaseId);
            var removed = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
            if (removed)
                Gates.TryRemove(id, out _);
            return removed;
        }
        finally
        {
            await ReleaseLeaseAsync(id, leaseId, CancellationToken.None);
        }
    }
}
