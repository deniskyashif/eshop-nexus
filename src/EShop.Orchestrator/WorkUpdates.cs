using EShop.Contracts;
using Microsoft.AspNetCore.SignalR;

namespace EShop.Orchestrator;

/// <summary>Workbench notifications contain no task data; clients re-query the Work API.</summary>
public sealed class WorkUpdatesHub : Hub;

public sealed class WorkChangedHandler(IHubContext<WorkUpdatesHub> hub)
    : IHandleMessages<ShippingExpenseApprovalRequested>,
    IHandleMessages<ShippingExpenseApprovalClosed>
{
    public Task Handle(ShippingExpenseApprovalRequested message, IMessageHandlerContext context) => Notify(context);

    public Task Handle(ShippingExpenseApprovalClosed message, IMessageHandlerContext context) => Notify(context);

    private Task Notify(IMessageHandlerContext context) =>
        hub.Clients.All.SendAsync("WorkChanged", context.CancellationToken);
}
