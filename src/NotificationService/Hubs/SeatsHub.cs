using Microsoft.AspNetCore.SignalR;

namespace NotificationService.Hubs;

public class SeatsHub : Hub
{
    public Task Subscribe(int courseId) =>
        Groups.AddToGroupAsync(Context.ConnectionId, $"course-{courseId}");

    public Task Unsubscribe(int courseId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, $"course-{courseId}");
}
