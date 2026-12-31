using EShop.Contracts;
using EShop.Nexus;

namespace EShop.Fulfillment;

public sealed class FulfillOrderData : ContainSagaData
{
    public string OrderId { get; set; } = "";
    public string Sku { get; set; } = "";
    public int Quantity { get; set; }
    public DateOnly? RequestedDeliveryBy { get; set; }
    public Guid OfferId { get; set; }
}

public sealed record OfferTimeout(Guid OfferId);

public sealed class FulfillOrderSaga(
    FulfillmentDb db,
    IConfiguration configuration) : Saga<FulfillOrderData>,
    IAmStartedByMessages<OrderReadyForFulfillment>,
    IAmStartedByMessages<OrderCancelled>,
    IHandleMessages<HoldResult>,
    IHandleMessages<Decision>,
    IHandleMessages<Confirmation>,
    IHandleMessages<HoldReleased>,
    IHandleMessages<OrderDispatched>,
    IHandleTimeouts<OfferTimeout>
{
    protected override void ConfigureHowToFindSaga(SagaPropertyMapper<FulfillOrderData> mapper) =>
        mapper.MapSaga(x => x.OrderId)
            .ToMessage<OrderReadyForFulfillment>(x => x.OrderId)
            .ToMessage<OrderCancelled>(x => x.OrderId)
            .ToMessage<HoldResult>(x => x.OrderId)
            .ToMessage<Decision>(x => x.OrderId)
            .ToMessage<Confirmation>(x => x.OrderId)
            .ToMessage<HoldReleased>(x => x.OrderId)
            .ToMessage<OrderDispatched>(x => x.OrderId);

    private async Task<Progress> Load(IMessageHandlerContext context)
    {
        db.Join(context.SynchronizedStorageSession);
        var row = await db.Progress.FindAsync([Data.OrderId], context.CancellationToken);
        if (row is not null)
            return row;
        var created = new Progress(Data.OrderId);
        db.Add(created);
        return created;
    }

    private Task Save(Progress row, string stage, IMessageHandlerContext context)
    {
        row.Stage = stage;
        return db.SaveChangesAsync(context.CancellationToken);
    }

    public async Task Handle(OrderReadyForFulfillment message, IMessageHandlerContext context)
    {
        Data.OrderId = message.OrderId;
        var row = await Load(context);
        if (row.Stage != "Submitted")
        {
            // Completed processes retain their public status even after saga data is deleted.
            if (row.Stage is "Cancelled" or "Dispatched" or "NeedsAttention")
                MarkAsComplete();
            return;
        }
        Data.Sku = message.Sku;
        Data.Quantity = message.Quantity;
        Data.RequestedDeliveryBy = message.RequestedDeliveryBy;
        row.RequestedDeliveryBy = message.RequestedDeliveryBy;
        row.ReplacementReason = message.ReplacementReason;
        await TryWarehouse(row, message.WarehouseId, context);
    }

    private async Task TryWarehouse(Progress row, string warehouse, IMessageHandlerContext context)
    {
        row.WarehouseId = warehouse;
        if (ShippingPolicy.Misses(warehouse, Data.RequestedDeliveryBy))
        {
            await TryFallback(row, context);
            return;
        }
        row.ExtraCost = ShippingPolicy.ExtraCost(warehouse);
        row.OfferId = Data.OfferId = Guid.NewGuid();
        row.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(configuration.GetValue("HoldSeconds", 1800));
        await Save(row, "Reserving", context);
        await context.Send("Inventory", new HoldStock(
            row.OrderId,
            row.OfferId,
            warehouse,
            Data.Sku,
            Data.Quantity,
            row.ExpiresAt));
    }

    // One fallback route in the demo. Exhaustion goes to support, never an infinite retry loop.
    private Task TryFallback(Progress row, IMessageHandlerContext context) =>
        row.WarehouseId == "UTR-01"
            ? TryWarehouse(row, "AMS-01", context)
            : Refer(row, context);

    public async Task Handle(HoldResult message, IMessageHandlerContext context)
    {
        var row = await Load(context);
        if (message.OfferId != Data.OfferId || row.Stage != "Reserving")
            return;
        if (!message.Held)
        {
            await TryFallback(row, context);
            return;
        }
        if (row.ExtraCost <= ShippingPolicy.AllowanceFor(row.ReplacementReason))
        {
            await Confirm(row, context);
            return;
        }
        await Save(row, "AwaitingApproval", context);
        await context.Publish(new ShippingExpenseApprovalRequested(
            row.OrderId,
            row.OfferId,
            row.WarehouseId,
            row.ExtraCost,
            row.ExpiresAt));
        await RequestTimeout(context, row.ExpiresAt, new OfferTimeout(row.OfferId));
    }

    public async Task Handle(Decision message, IMessageHandlerContext context)
    {
        var row = await Load(context);
        if (message.OfferId != Data.OfferId)
            return;
        if (message.Approved && row.Stage == "ApprovalSubmitted")
            await Confirm(row, context);
        if (!message.Approved && row.Stage == "DeclineSubmitted")
            await Release(row, context);
    }

    private async Task Confirm(Progress row, IMessageHandlerContext context)
    {
        await Save(row, "Confirming", context);
        await context.Send("Inventory", new ConfirmHold(row.OrderId, row.OfferId));
    }

    public async Task Handle(Confirmation message, IMessageHandlerContext context)
    {
        var row = await Load(context);
        if (message.OfferId != Data.OfferId || row.Stage != "Confirming")
            return;
        if (!message.Confirmed)
        {
            await Refer(row, context);
            return;
        }
        await Save(row, "ReadyForDispatch", context);
        await context.Publish(new ReadyForDispatch(row.OrderId, row.WarehouseId));
    }

    public async Task Timeout(OfferTimeout timeout, IMessageHandlerContext context)
    {
        var row = await Load(context);
        if (timeout.OfferId == Data.OfferId && row.Stage == "AwaitingApproval")
        {
            await Release(row, context);
            await context.Publish(new ShippingExpenseApprovalClosed(row.OrderId, row.OfferId));
        }
    }

    private async Task Release(Progress row, IMessageHandlerContext context)
    {
        await Save(row, "ReleasingHold", context);
        await context.Send("Inventory", new ReleaseHold(row.OrderId, row.OfferId));
    }

    public async Task Handle(HoldReleased message, IMessageHandlerContext context)
    {
        var row = await Load(context);
        if (message.OfferId == Data.OfferId && row.Stage == "ReleasingHold")
            await Refer(row, context);
    }

    private async Task Refer(Progress row, IMessageHandlerContext context)
    {
        await Save(row, "NeedsAttention", context);
        MarkAsComplete();
    }

    public async Task Handle(OrderCancelled message, IMessageHandlerContext context)
    {
        Data.OrderId = message.OrderId;
        var row = await Load(context);
        if (row.Stage == "AwaitingApproval")
            await context.Publish(new ShippingExpenseApprovalClosed(row.OrderId, row.OfferId));
        await Save(row, "Cancelled", context);
        MarkAsComplete();
    }

    public async Task Handle(OrderDispatched message, IMessageHandlerContext context)
    {
        await Save(await Load(context), "Dispatched", context);
        MarkAsComplete();
    }
}
