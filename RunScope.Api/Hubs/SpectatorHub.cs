using Microsoft.AspNetCore.SignalR;
using RunScope.Core.Models;

namespace RunScope.Api.Hubs;

public class SpectatorHub : Hub
{
    // Spectators call this to join the SignalR group for an event.
    // The racer's location updates are then broadcast to this group
    // via IHubContext<SpectatorHub> in EventEndpoints.
    public async Task JoinEvent(string eventId)
    {
        if (!Guid.TryParse(eventId, out var id)) return;
        await Groups.AddToGroupAsync(Context.ConnectionId, SpectatorGroups.ForEvent(id));
    }

    public async Task LeaveEvent(string eventId)
    {
        if (!Guid.TryParse(eventId, out var id)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SpectatorGroups.ForEvent(id));
    }

    // Spectators watching a group race join this instead - they then receive
    // updates for every runner in the group, each tagged with its eventId.
    public async Task JoinRaceGroup(string groupId)
    {
        if (!Guid.TryParse(groupId, out var id)) return;
        await Groups.AddToGroupAsync(Context.ConnectionId, SpectatorGroups.ForRaceGroup(id));
    }

    public async Task LeaveRaceGroup(string groupId)
    {
        if (!Guid.TryParse(groupId, out var id)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SpectatorGroups.ForRaceGroup(id));
    }
}

public static class SpectatorGroups
{
    public static string ForEvent(Guid eventId) => eventId.ToString();

    public static string ForRaceGroup(Guid groupId) => $"group:{groupId}";

    // Everyone who should hear about a change to this event: its own
    // spectators, plus the group race's spectators if it's part of one
    public static IReadOnlyList<string> For(Event ev) =>
        ev.GroupId is { } groupId
            ? [ForEvent(ev.Id), ForRaceGroup(groupId)]
            : [ForEvent(ev.Id)];
}
