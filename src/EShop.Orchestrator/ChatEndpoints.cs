using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EShop.Nexus;
using EShop.Orchestrator.Auth;
using EShop.Orchestrator.Guide;
using EShop.Orchestrator.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace EShop.Orchestrator;

/// <summary>
/// A chat turn: a new prompt, the user's decision on a pending tool approval, or the user's answer to a question
/// from a paused workflow (Prompt may then be empty).
/// </summary>
public sealed record AskRequest(
    string? Prompt,
    string? SessionId = null,
    ApprovalDecision? Approval = null,
    InputAnswer? Input = null,
    bool InvestigationOnly = false);
public sealed record ApprovalDecision(string RequestId, bool Approved);
public sealed record InputAnswer(string RequestId, string Value);
/// <summary>A tool call awaiting user approval, with the exact arguments that would run.</summary>
public sealed record ApprovalRequest(string RequestId, string Tool, IDictionary<string, object?>? Arguments);
/// <summary>A question from a paused workflow. <see cref="Error"/> is set when the previous answer was not usable.</summary>
public sealed record InputRequest(
    string RequestId,
    string Tool,
    string Field,
    string Question,
    IReadOnlyList<string> Options,
    string? Error = null);
public sealed record AskReply(string SessionId, string Reply, IReadOnlyList<ApprovalRequest>? Approvals = null,
    IReadOnlyList<InputRequest>? Inputs = null);

/// <summary>HTTP API for the workbench: /api/info, /api/chat, /api/chat/stream, /api/sessions.</summary>
public static partial class ChatEndpoints
{
    private const string SessionItemKey = nameof(ChatSession);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static void MapChatApi(this IEndpointRouteBuilder app, SessionStore sessions,
        string llmName, ToolRegistry registry, ToolAccessProvider access, AuthSettings auth, ILogger logger,
        GuideTools? guide = null)
    {
        var api = app.MapGroup("/api");
        if (auth.Enabled)
            api.RequireAuthorization();
        api.AddEndpointFilter((context, next) => ResolveSession(context, next, sessions));

        // Tool names per MCP server that the current user may use, read live so list changes show up.
        // The orchestrator-local Guide tools (learning mode) are listed as their own group.
        api.MapGet("/info", async (CancellationToken cancellationToken) =>
        {
            var userAccess = await access.GetAsync(cancellationToken);
            var servers = registry.Sources.ToDictionary(
                source => source.Name,
                source => source.Tools
                    .Where(tool => userAccess.Allows(tool, registry))
                    .Select(tool => tool.LocalName)
                    .ToArray());
            if (guide is not null)
                servers["Guide"] = [.. guide.LocalNames];
            return new
            {
                backend = llmName,
                auth = auth.Mode.ToString(),
                user = userAccess.UserName,
                roles = userAccess.IsRestricted
                    ? userAccess.Roles.ToDictionary(r => r.Key, r => r.Value.Order().ToArray())
                    : null,
                servers
            };
        });

        api.MapPost("/chat", (HttpContext http, AskRequest request, CancellationToken cancellationToken) =>
            HandleChatAsync(sessions.Agent, GetSession(http), request, registry, logger, cancellationToken));

        api.MapPost("/chat/stream",
            (HttpContext http, AskRequest request, CancellationToken cancellationToken) =>
                HandleChatStreamAsync(
                    http,
                    sessions.Agent,
                    GetSession(http),
                    request,
                    registry,
                    logger,
                    cancellationToken));

        api.MapDelete("/sessions/{id}",
            async (HttpContext http, string id, CancellationToken cancellationToken) =>
                await sessions.RemoveAsync(id, http.User.UserId(), cancellationToken)
                    ? Results.NoContent()
                    : Results.NotFound());
    }

    /// <summary>
    /// Shared by both chat endpoints: validates the prompt and resolves the session
    /// (creating one when no session ID is given).
    /// </summary>
    private static async ValueTask<object?> ResolveSession(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next, SessionStore sessions)
    {
        if (context.Arguments.OfType<AskRequest>().FirstOrDefault() is not { } request)
            return await next(context);

        if (string.IsNullOrWhiteSpace(request.Prompt) && request.Approval is null && request.Input is null)
            return Results.BadRequest(
                new
                {
                    error =
                        "A non-empty prompt, an approval decision or an input answer is required."
                });

        ChatSession session;
        var owner = context.HttpContext.User.UserId();

        if (string.IsNullOrWhiteSpace(request.SessionId))
            session = await sessions.CreateAsync(owner, context.HttpContext.RequestAborted);
        else
        {
            var existing = await sessions.GetAsync(request.SessionId, owner, context.HttpContext.RequestAborted);
            if (existing is null)
                return Results.NotFound(new { error = $"Unknown session '{request.SessionId}'." });
            session = existing;
        }

        context.HttpContext.Items[SessionItemKey] = session;

        return await next(context);
    }

    private static ChatSession GetSession(HttpContext http) => (ChatSession)http.Items[SessionItemKey]!;

    /// <summary>POST /api/chat: runs the agent and returns the full reply as JSON.</summary>
    private static async Task<IResult> HandleChatAsync(AIAgent agent, ChatSession session, AskRequest request,
        ToolRegistry registry, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            return await session.RunExclusiveAsync<IResult>(async ct =>
            {
                var turn = await PrepareTurnAsync(session, request, registry, ct);
                if (turn.Error is { } error)
                    return Results.NotFound(new { error });

                var reply = turn.Reply;
                if (turn.AgentInput is { } input)
                {
                    var response = await agent.RunAsync(input, session.AgentSession, cancellationToken: ct);
                    var contents = response.Messages.SelectMany(m => m.Contents).ToList();
                    turn.Approvals.AddRange(TrackApprovals(session, contents));
                    var calls = contents
                        .OfType<FunctionCallContent>()
                        .ToDictionary(call => call.CallId, call => call.Name);
                    foreach (var result in contents.OfType<FunctionResultContent>())
                    {
                        var pause = TrackPause(
                            session,
                            registry,
                            calls.GetValueOrDefault(result.CallId, ""),
                            result.Result);
                        if (pause.Input is { } question) turn.Inputs.Add(question);
                        if (pause.Approval is { } approval) turn.Approvals.Add(approval);
                    }
                    reply = response.Text;
                }

                return Results.Ok(new AskReply(session.Id, reply,
                    turn.Approvals.Count > 0 ? turn.Approvals : null, turn.Inputs.Count > 0 ? turn.Inputs : null));
            }, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(error, "Agent request failed.");
            return Results.Json(new { error = ErrorMessage(error), note = NexusAgent.FailureNote }, statusCode: 502);
        }
    }

    /// <summary>
    /// POST /api/chat/stream: runs the agent and streams NDJSON events
    /// (session → progress* → reply, or error). Tool calls/results from the MAF update
    /// stream become progress events; the reply text is sent once at the end.
    /// </summary>
    private static async Task HandleChatStreamAsync(HttpContext http, AIAgent agent, ChatSession session,
        AskRequest request, ToolRegistry registry, ILogger logger, CancellationToken cancellationToken)
    {
        http.Response.ContentType = "application/x-ndjson";
        http.Response.Headers.CacheControl = "no-cache";

        Task WriteEvent(object evt) => WriteEventAsync(http.Response, evt, cancellationToken);

        try
        {
            await session.RunExclusiveAsync(async ct =>
            {
                await WriteEvent(new { type = "session", sessionId = session.Id });
                var turn = await PrepareTurnAsync(session, request, registry, ct);
                
                if (turn.Error is { } error)
                {
                    await WriteEvent(new { type = "error", error, note = "" });
                    return false;
                }

                foreach (var message in turn.Progress)
                    await WriteEvent(new { type = "progress", message });

                foreach (var approval in turn.Approvals)
                    await WriteEvent(new { type = "approval", approval.RequestId, approval.Tool, approval.Arguments });

                foreach (var question in turn.Inputs)
                    await WriteEvent(InputEvent(question));

                if (turn.AgentInput is not { } input)
                {
                    await WriteEvent(new { type = "reply", sessionId = session.Id, reply = turn.Reply });
                    return true;
                }

                await WriteEvent(
                    new
                    {
                        type = "progress",
                        message = request.Approval is { Approved: false }
                            ? "Declining…"
                            : "Analyzing request…"
                    });

                var calls = new Dictionary<string, string>();
                var reply = new StringBuilder();

                await foreach (var update in agent.RunStreamingAsync(
                    input,
                    session.AgentSession,
                    cancellationToken: ct))
                {
                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            case FunctionCallContent call:
                                calls[call.CallId] = call.Name;
                                await WriteEvent(
                                    new
                                    {
                                        type = "progress",
                                        message = $"→ Calling {call.Name}{FormatArgs(call.Arguments)}"
                                    });
                                break;
                            case FunctionResultContent result:
                                var name = calls.GetValueOrDefault(result.CallId, "tool");

                                foreach (var step in WorkflowSteps(result))
                                    await WriteEvent(new { type = "progress", message = $"  {step}" });
                                
                                var pause = TrackPause(session, registry, name, result.Result);
                                
                                await WriteEvent(
                                    new
                                    {
                                        type = "progress",
                                        message = IsFailure(result)
                                            ? $"✗ {name} failed"
                                            : pause.Input is not null
                                                ? $"⏸ {name} paused for input"
                                                : pause.Approval is not null
                                                    ? $"⏸ {name} paused for approval"
                                                    : $"✓ {name} completed"
                                    });
                                
                                if (Forbidden(result) is { } denial)
                                    await WriteEvent(new { type = "forbidden", tool = name, message = denial });
                                
                                if (pause.Input is { } question)
                                    await WriteEvent(InputEvent(question));
                                
                                if (pause.Approval is { } workflowApproval)
                                    await WriteEvent(
                                        new
                                        {
                                            type = "approval",
                                            workflowApproval.RequestId,
                                            workflowApproval.Tool,
                                            workflowApproval.Arguments
                                        });
                                
                                break;
                            case ToolApprovalRequestContent approvalRequest:
                                foreach (var approval in TrackApprovals(session, [approvalRequest]))
                                    await WriteEvent(
                                        new
                                        {
                                            type = "approval",
                                            approval.RequestId,
                                            approval.Tool,
                                            approval.Arguments
                                        });
                                
                                break;
                            case TextContent text:
                                reply.Append(text.Text);
                                break;
                        }
                    }
                }

                await WriteEvent(new { type = "reply", sessionId = session.Id, reply = reply.ToString() });

                return true;
            }, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(error, "Agent stream failed.");
            await WriteEvent(new { type = "error", error = ErrorMessage(error), note = NexusAgent.FailureNote });
        }
    }

    /// <summary>
    /// MAF reports invocation errors via <see cref="FunctionResultContent.Exception"/> or an "Error:" string;
    /// MCP tool errors arrive as a CallToolResult with isError=true.
    /// </summary>
    private static bool IsFailure(FunctionResultContent result) => result.Exception is not null || result.Result switch
    {
        string text => text.StartsWith("Error:", StringComparison.Ordinal),
        JsonElement { ValueKind: JsonValueKind.Object } json =>
            json.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True,
        ModelContextProtocol.Protocol.CallToolResult callResult => callResult.IsError == true,
        _ => false
    };

    /// <summary>The "Forbidden: ..." message of an MCP server that denied the call (directly or inside a workflow), if any.</summary>
    private static string? Forbidden(FunctionResultContent result)
    {
        var texts = result.Result switch
        {
            string value => [value],
            JsonElement json => StringValues(json),
            ModelContextProtocol.Protocol.CallToolResult callResult =>
                callResult.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(block => block.Text),
            _ => [result.Result?.ToString() ?? ""]
        };
        return texts.Select(text => ForbiddenMessage().Match(text)).FirstOrDefault(match => match.Success)?.Value;
    }

    /// <summary>Every string in a JSON value, unescaped (tool results nest the text, e.g. content[].text or a workflow Message).</summary>
    private static IEnumerable<string> StringValues(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.String => [json.GetString()!],
        JsonValueKind.Object => json.EnumerateObject().SelectMany(property => StringValues(property.Value)),
        JsonValueKind.Array => json.EnumerateArray().SelectMany(StringValues),
        _ => []
    };

    [GeneratedRegex("""Forbidden: [^\n]*?\.(?=\s|$)""")]
    private static partial Regex ForbiddenMessage();

    /// <summary>What a request turns into before (or instead of) running the agent.</summary>
    private sealed class Turn
    {
        public List<string> Progress { get; } = [];
        public List<ApprovalRequest> Approvals { get; } = [];
        public List<InputRequest> Inputs { get; } = [];
        /// <summary>The message to run the agent with; null when the turn is answered without the model.</summary>
        public List<ChatMessage>? AgentInput { get; set; }
        public string Reply { get; set; } = "";
        public string? Error { get; set; }
    }

    /// <summary>
    /// Continues paused workflows without the model. An answer to a workflow question, or a decision on an approval the
    /// workflow asked for, is sent to the workflow's continuation tool on its MCP server (never offered to the model).
    /// When the workflow pauses again, the new question or approval is sent to the user. Otherwise its result goes to the
    /// agent to report. Any other request becomes agent input (<see cref="BuildInput"/>); a new prompt abandons paused workflows.
    /// </summary>
    private static async Task<Turn> PrepareTurnAsync(ChatSession session, AskRequest request, ToolRegistry registry, CancellationToken ct)
    {
        var turn = new Turn();
        session.AgentSession.StateBag.SetValue(
            ChatSession.InvestigationOnlyStateKey,
            request.InvestigationOnly ? "readOnly" : "normal");
        if (request.InvestigationOnly && (request.Approval is not null || request.Input is not null))
        {
            turn.Error = "Tool confirmations and workflow decisions are unavailable during a read-only investigation.";
            return turn;
        }

        if (request.Input is { } answer)
        {
            if (!session.PendingInputs.Remove(answer.RequestId, out var input))
            {
                turn.Error = $"No pending input '{answer.RequestId}'.";
                return turn;
            }
            var value = answer.Value?.Trim() ?? "";
            await session.CheckpointAsync(ct);
            var workflow = input.Workflow;
            turn.Progress.Add($"→ Resuming {workflow.Tool} ({input.Field}={value})");
            await ContinueAsync(turn, session, workflow, registry.CallAsync(workflow.Server, workflow.Continuation.Answer,
                new Dictionary<string, object?> { ["runId"] = answer.RequestId, ["answer"] = value }, ct),
                $"the user answered {input.Field}={value}");
            return turn;
        }

        if (request.Approval is { } decision && session.PendingWorkflowApprovals.Remove(decision.RequestId, out var approval))
        {
            await session.CheckpointAsync(ct);
            var workflow = approval.Workflow;
            turn.Progress.Add(decision.Approved ? $"→ Resuming {workflow.Tool} (approved)" : $"✗ {workflow.Tool} declined");
            await ContinueAsync(turn, session, workflow, registry.CallAsync(workflow.Server, workflow.Continuation.Decide,
                new Dictionary<string, object?> { ["runId"] = decision.RequestId, ["approved"] = decision.Approved }, ct),
                decision.Approved ? "the user approved" : "the user declined");
            return turn;
        }

        if (request.Approval is null)
            await session.CancelPausedWorkflowsAsync(registry, ct);
        else if (session.PendingApprovals.ContainsKey(request.Approval.RequestId))
        {
            // Saved before the tool can run, so that a confirmation is never used twice, even after a crash.
            if (!session.ConsumedApprovals.Add(request.Approval.RequestId))
            {
                turn.Error = "This confirmation was already used and its outcome is unknown. " +
                    "Check the current state before asking again.";
                return turn;
            }
            await session.CheckpointAsync(ct);
        }
        turn.AgentInput = BuildInput(session, request);
        if (turn.AgentInput is null)
            turn.Error = $"No pending approval '{request.Approval!.RequestId}'.";
        return turn;
    }

    /// <summary>Records the resumed workflow's result: another pause for the user, or a final result for the agent.</summary>
    private static async Task ContinueAsync(Turn turn, ChatSession session, PausedWorkflow workflow, Task<ToolResult> resume, string reason)
    {
        var (isError, text) = await resume;
        var result = isError ? default : ParseJson(text);
        turn.Progress.AddRange(WorkflowSteps(result).Select(step => $"  {step}"));
        var pause = TrackPause(session, workflow, result);
        if (pause.Input is { } question)
        {
            turn.Inputs.Add(question);
            turn.Reply = question.Error ?? question.Question;
            return;
        }
        if (pause.Approval is { } approval)
        {
            turn.Approvals.Add(approval);
            turn.Reply = pause.Message ?? "";
            return;
        }
        turn.Progress.Add(isError ? $"✗ {workflow.Tool} failed" : $"✓ {workflow.Tool} completed");
        turn.AgentInput = [new ChatMessage(ChatRole.User,
            $"{workflow.Tool} continued after {reason}. Report this result to the user:\n{text}")];
    }

    private static JsonElement ParseJson(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(text);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private sealed record Pause(InputRequest? Input = null, ApprovalRequest? Approval = null, string? Message = null);

    /// <summary>Records what a workflow tool's result waits for, if anything. Only tools that publish a continuation can pause.</summary>
    private static Pause TrackPause(ChatSession session, ToolRegistry registry, string tool, object? result) =>
        ResultJson(result) is { } json && registry.Tools.FirstOrDefault(t => t.Name == tool) is { Continuation: { } continuation } descriptor
            ? TrackPause(session, new PausedWorkflow(tool, descriptor.Source, continuation), json)
            : new Pause();

    /// <summary>
    /// A paused workflow result has an <c>input</c> object (a question) or an <c>approval</c> object (the exact change
    /// it is about to make). Either is stored on the session until the user responds.
    /// </summary>
    private static Pause TrackPause(ChatSession session, PausedWorkflow workflow, JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
            return new Pause();
        var message = result.TryGetProperty("message", out var text) ? text.GetString() : null;

        if (result.TryGetProperty("approval", out var approval) && approval.ValueKind == JsonValueKind.Object &&
            approval.GetProperty("requestId").GetString() is { } approvalId)
        {
            session.PendingWorkflowApprovals[approvalId] = new PendingWorkflowApproval(workflow);
            var arguments = approval.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object
                ? args.EnumerateObject().ToDictionary(arg => arg.Name, arg => (object?)arg.Value.Clone())
                : null;
            return new Pause(Approval: new ApprovalRequest(approvalId, workflow.Tool, arguments), Message: message);
        }

        if (result.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object &&
            input.GetProperty("requestId").GetString() is { } requestId)
        {
            var field = input.GetProperty("field").GetString() ?? "";
            var question = input.GetProperty("question").GetString() ?? "";
            string[] options = input.TryGetProperty("options", out var values) && values.ValueKind == JsonValueKind.Array
                ? [.. values.EnumerateArray().Select(value => value.GetString() ?? "")]
                : [];
            session.PendingInputs[requestId] = new PendingWorkflowInput(workflow, field, question, options);
            return new Pause(
                Input: new InputRequest(
                    requestId,
                    workflow.Tool,
                    field,
                    question,
                    options,
                    message != question ? message : null));
        }
        return new Pause();
    }

    private static object InputEvent(InputRequest input) =>
        new
        {
            type = "input",
            input.RequestId,
            input.Tool,
            input.Field,
            input.Question,
            input.Options,
            input.Error
        };

    /// <summary>
    /// Turns the request into agent input. An approval decision becomes a <see cref="ToolApprovalResponseContent"/>
    /// for the stored request; any other pending approval is rejected, because every request needs a response.
    /// A new prompt implicitly declines all pending approvals. Returns null if the referenced approval is unknown.
    /// </summary>
    private static List<ChatMessage>? BuildInput(ChatSession session, AskRequest request)
    {
        var contents = new List<AIContent>();
        if (request.Approval is { } decision)
        {
            if (!session.PendingApprovals.Remove(decision.RequestId, out var pending))
                return null;
            contents.Add(pending.CreateResponse(decision.Approved, decision.Approved ? null : "The user declined."));
            contents.AddRange(session.PendingApprovals.Values.Select(p => p.CreateResponse(
                false,
                RejectionReason(
                    session,
                    p,
                    "Not run: operations are confirmed one at a time. Propose it again if it is still needed."))));
        }
        else
        {
            contents.AddRange(session.PendingApprovals.Values.Select(p => p.CreateResponse(
                false,
                RejectionReason(session, p, "Superseded by a new request."))));
        }
        session.PendingApprovals.Clear();
        session.ConsumedApprovals.Clear();

        if (!string.IsNullOrWhiteSpace(request.Prompt))
            contents.Add(new TextContent(request.Prompt));
        return [new ChatMessage(ChatRole.User, contents)];
    }

    private static string RejectionReason(ChatSession session, ToolApprovalRequestContent approval, string otherwise) =>
        session.ConsumedApprovals.Contains(approval.RequestId)
            ? "Outcome unknown: the user confirmed this earlier, but that turn was interrupted. Check the current state."
            : otherwise;

    /// <summary>Stores every approval request, but asks the user about only one at a time.</summary>
    private static List<ApprovalRequest> TrackApprovals(ChatSession session, IEnumerable<AIContent> contents)
    {
        var approvals = new List<ApprovalRequest>();
        foreach (var request in contents.OfType<ToolApprovalRequestContent>())
        {
            var alreadyAsked = session.PendingApprovals.Count > 0;
            session.PendingApprovals[request.RequestId] = request;
            if (alreadyAsked)
                continue;
            var call = request.ToolCall as FunctionCallContent;
            approvals.Add(new ApprovalRequest(request.RequestId, call?.Name ?? "tool", call?.Arguments));
        }
        return approvals;
    }

    /// <summary>Workflow tools may report their executed steps in a "steps" array; surface them as progress lines.</summary>
    private static IEnumerable<string> WorkflowSteps(FunctionResultContent result) =>
        ResultJson(result.Result) is { } json ? WorkflowSteps(json) : [];

    /// <summary>
    /// The business JSON of a tool result. MCP tool results reach the agent as a JSON value, or as text content holding
    /// the JSON (a single block, or a list of content).
    /// </summary>
    private static JsonElement? ResultJson(object? result) => result switch
    {
        JsonElement json => json,
        TextContent text => ParseJson(text.Text) is { ValueKind: not JsonValueKind.Undefined } parsed ? parsed : null,
        string text => ParseJson(text) is { ValueKind: not JsonValueKind.Undefined } parsed ? parsed : null,
        IEnumerable<AIContent> contents => contents.OfType<TextContent>().Select(c => ResultJson(c)).FirstOrDefault(j => j is not null),
        _ => null
    };

    private static IEnumerable<string> WorkflowSteps(JsonElement json) =>
        json.ValueKind == JsonValueKind.Object &&
        json.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array
            ? steps.EnumerateArray().Select(step => step.GetString() ?? "").Where(step => step.Length > 0).ToList()
            : [];

    private static string FormatArgs(IDictionary<string, object?>? args)
    {
        if (args is not { Count: > 0 }) return "";
        var text = string.Join(", ", args.Select(a => $"{a.Key}={a.Value}"));
        return $" ({(text.Length > 120 ? text[..120] + "…" : text)})";
    }

    private static async Task WriteEventAsync(HttpResponse response, object evt, CancellationToken cancellationToken)
    {
        await response.WriteAsync(JsonSerializer.Serialize(evt, JsonOptions) + "\n", cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }

    private static string ErrorMessage(Exception error) =>
        error is OperationCanceledException ? "The request timed out." : error.Message;
}
