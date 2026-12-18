using EShop.Contracts;
using Microsoft.AspNetCore.SignalR;

namespace EShop.Fulfillment;

// Invalidate only. No task data or actions travel over this public notification channel.
public sealed class InboxHub : Hub;

public sealed class RefreshInbox(IHubContext<InboxHub> hub) : IHandleMessages<WarehouseApprovalRequested>
{
    public Task Handle(WarehouseApprovalRequested message, IMessageHandlerContext context) =>
        hub.Clients.All.SendAsync("changed", context.CancellationToken);
}
