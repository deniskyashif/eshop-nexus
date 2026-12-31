using EShop.Contracts;
using Microsoft.AspNetCore.SignalR;

namespace EShop.Orchestrator;

/// <summary>Workbench notifications contain no task data; clients re-query the Work API.</summary>
public sealed class WorkUpdatesHub : Hub;

public sealed class WorkChangedHandler(IHubContext<WorkUpdatesHub> hub)
    : IHandleMessages<ShippingExpenseApprovalRequested>
{
    public Task Handle(ShippingExpenseApprovalRequested message, IMessageHandlerContext context) =>
        hub.Clients.All.SendAsync("WorkChanged", context.CancellationToken);
}
