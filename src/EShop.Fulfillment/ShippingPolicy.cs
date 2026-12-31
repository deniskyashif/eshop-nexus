namespace EShop.Fulfillment;

/// <summary>What shipping costs and how much of it needs no approval. Used for both estimates and actual offers.</summary>
internal static class ShippingPolicy
{
    public const string Damaged = "Damaged";

    public static decimal ExtraCost(string warehouse) => warehouse == "AMS-01" ? 45m : 0m;

    public static decimal AllowanceFor(string? replacementReason) => replacementReason == Damaged ? 20m : 0m;
}
