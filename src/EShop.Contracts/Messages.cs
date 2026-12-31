namespace EShop.Contracts;

// Public contracts only. The demo has one fulfillment instance per order.
public sealed record OrderReadyForFulfillment(
    string OrderId,
    string Sku,
    int Quantity,
    string WarehouseId,
    DateOnly? RequestedDeliveryBy = null,
    string? ReplacementReason = null) : IEvent;

public sealed record OrderCancelled(string OrderId) : IEvent;
public sealed record OrderDispatched(string OrderId) : IEvent;
public sealed record ReadyForDispatch(string OrderId, string WarehouseId) : IEvent;

public sealed record HoldStock(
    string OrderId,
    Guid OfferId,
    string WarehouseId,
    string Sku,
    int Quantity,
    DateTimeOffset ExpiresAt) : ICommand;

public sealed record HoldResult(string OrderId, Guid OfferId, bool Held) : IMessage;
public sealed record ConfirmHold(string OrderId, Guid OfferId) : ICommand;
public sealed record Confirmation(string OrderId, Guid OfferId, bool Confirmed) : IMessage;
public sealed record ReleaseHold(string OrderId, Guid OfferId) : ICommand;
public sealed record HoldReleased(string OrderId, Guid OfferId) : IMessage;

public sealed record ShippingExpenseApprovalRequested(
    string OrderId,
    Guid OfferId,
    string WarehouseId,
    decimal ExtraCost,
    DateTimeOffset ExpiresAt) : IEvent;

/// <summary>The offer no longer awaits a decision: it was decided, it expired or the order was cancelled.</summary>
public sealed record ShippingExpenseApprovalClosed(string OrderId, Guid OfferId) : IEvent;
