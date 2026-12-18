using ModelContextProtocol;

namespace EShop.Nexus;

internal sealed class DomainError(int statusCode, string message) : McpException(message)
{
    public int StatusCode { get; } = statusCode;
    public static DomainError BadRequest(string message) => new(400, message);
    public static DomainError NotFound(string message) => new(404, message);
    public static DomainError Conflict(string message) => new(409, message);
}

internal static class Guard
{
    public static void Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw DomainError.BadRequest($"{name} is required.");
    }

    public static void Positive(int value, string name)
    {
        if (value <= 0)
            throw DomainError.BadRequest($"{name} must be greater than zero.");
    }
}

internal static class DomainErrorHandling
{
    public static void UseDomainErrors(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (DomainError error)
            {
                app.Logger.LogWarning("HTTP operation rejected: {Message}", error.Message);
                await Results.Problem(statusCode: error.StatusCode, detail: error.Message).ExecuteAsync(context);
            }
        });
    }
}
