# Long-running processes

These processes wait for messages, people or timers, and survive restarts while PostgreSQL and RabbitMQ keep running.
Click a diagram to open it full size. In the opened SVG file, click an element to jump to its code or to the other
process. GitHub's preview doesn't follow links inside images, so use the tables there.

| Process | Owner | Kind |
|---|---|---|
| [Fulfill an order](#fulfill-an-order) | Fulfillment | NServiceBus saga |
| [Hold stock](#hold-stock) | Inventory | Message handlers and a delayed message |

## Fulfill an order

[![BPMN diagram of order fulfillment](fulfillment.svg)](fulfillment.svg)

[Model](fulfillment.bpmn) · [Saga](../../src/EShop.Fulfillment/FulfillOrderSaga.cs) ·
[Demo](../walkthroughs/durable-fulfillment.md) · Next: [Hold stock](#hold-stock)

| Step | Stage | Code |
|---|---|---|
| Order accepted | `Submitted` | [`Handle(OrderReadyForFulfillment)`](../../src/EShop.Fulfillment/FulfillOrderSaga.cs#L56) |
| Hold stock ([subprocess](#hold-stock)) | `Reserving` | [`TryWarehouse`](../../src/EShop.Fulfillment/FulfillOrderSaga.cs#L75) |
| Check the allowance | | [`Handle(HoldResult)`](../../src/EShop.Fulfillment/FulfillOrderSaga.cs#L102) |
| Manager decides | `AwaitingApproval`, then `ApprovalSubmitted` or `DeclineSubmitted` | [`Handle(Decision)`](../../src/EShop.Fulfillment/FulfillOrderSaga.cs#L127) |
| Offer expires | | [`Timeout`](../../src/EShop.Fulfillment/FulfillOrderSaga.cs#L158) |
| Confirm the hold | `Confirming`, then `ReadyForDispatch` | [`Handle(Confirmation)`](../../src/EShop.Fulfillment/FulfillOrderSaga.cs#L144) |
| Release the hold | `ReleasingHold` | [`Release`](../../src/EShop.Fulfillment/FulfillOrderSaga.cs#L168) |
| Needs attention | `NeedsAttention` | [`Refer`](../../src/EShop.Fulfillment/FulfillOrderSaga.cs#L181) |
| Order cancelled | `Cancelled` | [`Handle(OrderCancelled)`](../../src/EShop.Fulfillment/FulfillOrderSaga.cs#L187) |
| Dispatched | `Dispatched` | [`Handle(OrderDispatched)`](../../src/EShop.Fulfillment/FulfillOrderSaga.cs#L197) |

A warehouse that can't meet the requested delivery date is skipped without a hold.

## Hold stock

[![BPMN diagram of a stock hold](stock-hold.svg)](stock-hold.svg)

[Model](stock-hold.bpmn) · [Handlers](../../src/EShop.Inventory/Reservations.cs) ·
Previous: [Fulfill an order](#fulfill-an-order)

| Step | Code |
|---|---|
| Hold requested, reserve stock | [`Handle(HoldStock)`](../../src/EShop.Inventory/Reservations.cs#L76) |
| Confirm | [`Handle(ConfirmHold)`](../../src/EShop.Inventory/Reservations.cs#L109) |
| Release requested | [`Handle(ReleaseHold)`](../../src/EShop.Inventory/Reservations.cs#L124) |
| Expiry reached | [`Handle(ExpireHold)`](../../src/EShop.Inventory/Reservations.cs#L136) |
| Order cancelled or dispatched | [`Finish`](../../src/EShop.Inventory/Reservations.cs#L153) |

## Changing a diagram

Edit the `.bpmn` file in a BPMN modeler, then render the SVG files from the repository root:

```sh
node doc/processes/render.mjs
```

The script needs Node.js and downloads `bpmn-to-image` with a headless browser. If that browser doesn't start, set
`PUPPETEER_EXECUTABLE_PATH` to an installed Chrome. Links to code use line numbers, so update them in the script and
this page when the code moves.
