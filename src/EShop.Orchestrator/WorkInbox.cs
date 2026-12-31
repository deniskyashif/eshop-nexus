using System.Net;
using EShop.Orchestrator.Auth;
using EShop.Nexus;

namespace EShop.Orchestrator;

internal static class WorkInbox
{
    public static void MapWorkInbox(
        this WebApplication app,
        AuthSettings auth,
        IDownstreamTokenProvider? tokens,
        IHttpClientFactory clients)
    {
        var group = app.MapGroup("/api/work");
        if (auth.Enabled)
            group.RequireAuthorization();

        group.MapGet("", async (HttpContext context, CancellationToken ct) =>
            await Call(context, HttpMethod.Get, "/pending-approvals", auth, tokens, clients, ct));
        group.MapPost("/{offerId:guid}/{action:regex(^(approve|decline)$)}", async (
            HttpContext context,
            Guid offerId,
            string action,
            CancellationToken ct) =>
            await Call(
                context,
                HttpMethod.Post,
                $"/shipping-offers/{offerId}/{action}",
                auth,
                tokens,
                clients,
                ct));
    }

    private static async Task<IResult> Call(
        HttpContext context,
        HttpMethod method,
        string path,
        AuthSettings auth,
        IDownstreamTokenProvider? tokens,
        IHttpClientFactory clients,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (auth.Enabled)
        {
            if (tokens is null || context.User.Identity?.IsAuthenticated != true)
                return Results.Unauthorized();
            var token = await tokens.GetUserTokenAsync(context.User, "Fulfillment", cancellationToken);
            request.Headers.Authorization = new("Bearer", token);
        }

        using var response = await clients.CreateClient("FulfillmentWork").SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";
        if (response.IsSuccessStatusCode)
            return Results.Content(content, contentType, statusCode: (int)response.StatusCode);

        if (response.StatusCode == HttpStatusCode.Forbidden)
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (response.StatusCode == HttpStatusCode.Conflict)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: content);
        return Results.Problem(statusCode: (int)response.StatusCode, detail: content);
    }
}
