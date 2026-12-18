using EShop.Nexus;
using EShop.Orchestrator.Tools;

namespace EShop.Orchestrator;

internal static class WorkInbox
{
    public static void MapWorkInbox(this WebApplication app, ToolRegistry registry, AuthSettings auth)
    {
        var group = app.MapGroup("/api/work");
        if (auth.Enabled)
            group.RequireAuthorization();

        async Task<IResult> Call(string tool, Dictionary<string, object?> args, CancellationToken ct)
        {
            var result = await registry.CallAsync("Fulfillment", tool, args, ct);
            if (!result.IsError)
                return Results.Content(result.Text, "application/json");
            return result.Text.StartsWith("Forbidden:", StringComparison.Ordinal)
                ? Results.StatusCode(403)
                : Results.Problem(statusCode: 409, detail: result.Text);
        }

        group.MapGet("", (CancellationToken ct) => Call("ListPendingApprovals", [], ct));
        group.MapPost("/{offerId:guid}/{approved:bool}", (Guid offerId, bool approved, CancellationToken ct) =>
            Call("DecideWarehouseChange", new()
            {
                ["offerId"] = offerId,
                ["approved"] = approved
            }, ct));
    }
}
