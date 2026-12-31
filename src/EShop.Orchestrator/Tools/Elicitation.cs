using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;

namespace EShop.Orchestrator.Tools;

/// <summary>A question an MCP server elicited while running a tool.</summary>
public sealed record ElicitedQuestion(
    string Field,
    string Question,
    IReadOnlyList<string> Options);

/// <summary>The result the agent sees for a tool call that waits for the user.</summary>
public sealed record InputRequiredResult(ElicitedQuestion Question)
{
    public string Status => "input_required";
}

internal sealed class ElicitationRequiredException(ElicitedQuestion question) : Exception(question.Question)
{
    public ElicitedQuestion Question { get; } = question;
}

/// <summary>
/// MCP elicitation across HTTP requests. A question with no answer yet abandons the tool call, so that the user can be
/// asked. Once they reply, the tool is called again and the answer is supplied when the server repeats the question.
/// This relies on servers asking before they change anything.
/// </summary>
internal static class Elicitation
{
    private static readonly AsyncLocal<Dictionary<string, string>?> Answers = new();

    /// <summary>Supplies answers, by field name, to the calls made until the scope is disposed. Each is used once.</summary>
    public static IDisposable Answer(IReadOnlyDictionary<string, string> answers)
    {
        Answers.Value = new Dictionary<string, string>(answers);
        return new Scope();
    }

    public static ValueTask<ElicitResult> HandleAsync(ElicitRequestParams? request, CancellationToken cancellationToken)
    {
        // Only single-field forms are supported: the workbench asks one question at a time.
        if (request?.RequestedSchema?.Properties is not { Count: 1 } properties)
            return ValueTask.FromResult(new ElicitResult { Action = "decline" });

        var (field, schema) = properties.Single();
        if (Answers.Value?.Remove(field, out var answer) == true)
        {
            return ValueTask.FromResult(new ElicitResult
            {
                Action = "accept",
                Content = new Dictionary<string, JsonElement> { [field] = JsonSerializer.SerializeToElement(answer) }
            });
        }

        var options = schema is ElicitRequestParams.UntitledSingleSelectEnumSchema choice ? choice.Enum : [];
        throw new ElicitationRequiredException(new ElicitedQuestion(field, request.Message, [.. options]));
    }

    private sealed class Scope : IDisposable
    {
        public void Dispose() => Answers.Value = null;
    }
}

/// <summary>Ends the agent's turn when a tool needs an answer from the user, so the model cannot answer for them.</summary>
internal sealed class ElicitingFunction(AIFunction inner) : DelegatingAIFunction(inner)
{
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            return await base.InvokeCoreAsync(arguments, cancellationToken);
        }
        catch (ElicitationRequiredException pause)
        {
            if (FunctionInvokingChatClient.CurrentContext is { } context)
                context.Terminate = true;
            return new InputRequiredResult(pause.Question);
        }
    }
}
