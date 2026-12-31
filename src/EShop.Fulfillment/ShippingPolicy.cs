namespace EShop.Fulfillment;

/// <summary>When shipments arrive, what they cost and how much needs no approval. Used for estimates and offers.</summary>
internal static class ShippingPolicy
{
    public const string Damaged = "Damaged";

    /// <summary>The fixed demo schedule, or null for a warehouse without a delivery route.</summary>
    public static (string Method, DateOnly Arrival)? Route(string warehouse)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return warehouse switch
        {
            "AMS-01" => ("Saturday delivery", Next(today, DayOfWeek.Saturday)),
            "UTR-01" => ("Friday collection 14:00–18:00", Next(today, DayOfWeek.Friday)),
            _ => null
        };
    }

    public static bool Misses(string warehouse, DateOnly? requestedDeliveryBy) =>
        requestedDeliveryBy is { } deadline && !(Route(warehouse) is { } route && route.Arrival <= deadline);

    public static decimal ExtraCost(string warehouse) => warehouse == "AMS-01" ? 45m : 0m;

    public static decimal AllowanceFor(string? replacementReason) => replacementReason == Damaged ? 20m : 0m;

    private static DateOnly Next(DateOnly date, DayOfWeek dayOfWeek)
    {
        var days = ((int)dayOfWeek - (int)date.DayOfWeek + 7) % 7;
        return date.AddDays(days == 0 ? 7 : days);
    }
}
