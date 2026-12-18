using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RunScope.Api.Features.Series;
using RunScope.Api.Hubs;
using RunScope.Core.Data;
using RunScope.Core.Models;

namespace RunScope.Api.Features.Events;

// Saves GPS points pushed by the runner's phone. Points can arrive late and
// out of order (a stretch with no signal is sent once the phone is back
// online), so each one is kept unless the run already has a point at that
// exact time. Points that turn up after the run is over still count, as long
// as they're from before it ended, and the run's splits are worked out again.
public static class LocationIngest
{
    public const int MaxBatch = 500;

    // Returns how many points were saved
    public static async Task<int> SaveAsync(
        RunScopeDbContext db,
        IHubContext<SpectatorHub> hub,
        Event ev,
        IReadOnlyCollection<PushLocationRequest> requests,
        ILogger? log = null)
    {
        // How far behind the phone is: a backlog arriving shows up as old points
        if (log is not null && requests.Count > 0)
        {
            var now = DateTime.UtcNow;
            var ages = requests.Select(r => (now - r.Timestamp.ToUniversalTime()).TotalSeconds).ToList();
            log.LogInformation(
                "Locations for event {EventId} ({Status}): {Count} point(s), newest {NewestAge:F0}s old, oldest {OldestAge:F0}s old",
                ev.Id, ev.Status, requests.Count, ages.Min(), ages.Max());
        }

        var live = ev.Status is EventStatus.Pending or EventStatus.Active;
        var done = ev.Status is EventStatus.Finished or EventStatus.Ended;
        if (!live && !done) return 0;

        // A finished run only takes points from before its finish (or its end)
        var cutoff = done ? ev.FinishedAt ?? ev.EndedAt : null;

        var candidates = requests
            .Where(r => r.Coordinates is { Length: 2 } &&
                        double.IsFinite(r.Coordinates[0]) && double.IsFinite(r.Coordinates[1]) &&
                        double.IsFinite(r.DistanceFromStart) &&
                        (cutoff is null || r.Timestamp <= cutoff))
            .GroupBy(r => r.Timestamp)
            .Select(g => g.First())
            .OrderBy(r => r.Timestamp)
            .ToList();
        if (candidates.Count == 0) return 0;

        var from = candidates[0].Timestamp;
        var to = candidates[^1].Timestamp;
        var existing = (await db.EventLocations
                .Where(l => l.EventId == ev.Id && l.Timestamp >= from && l.Timestamp <= to)
                .Select(l => l.Timestamp)
                .ToListAsync())
            .ToHashSet();

        var newestBefore = live
            ? await db.EventLocations
                .Where(l => l.EventId == ev.Id)
                .OrderByDescending(l => l.Timestamp)
                .Select(l => (DateTime?)l.Timestamp)
                .FirstOrDefaultAsync()
            : null;

        var added = new List<EventLocation>();
        foreach (var r in candidates)
        {
            if (existing.Contains(r.Timestamp)) continue;
            var location = new EventLocation
            {
                Id = Guid.NewGuid(),
                EventId = ev.Id,
                Longitude = r.Coordinates[0],
                Latitude = r.Coordinates[1],
                DistanceFromStart = r.DistanceFromStart,
                CurrentPaceSecondsPerMile = Finite(r.CurrentPaceSecondsPerMile),
                AveragePaceSecondsPerMile = Finite(r.AveragePaceSecondsPerMile),
                Timestamp = r.Timestamp,
            };
            db.EventLocations.Add(location);
            added.Add(location);
        }
        if (added.Count == 0) return 0;

        await db.SaveChangesAsync();

        if (done)
        {
            // The run's already over, so its saved splits were missing these points
            if (ev.StartedAt is not null) await RunSplitStore.SaveTrackedAsync(db, ev);
            return added.Count;
        }

        // Spectators follow the runner's latest position; a backlog of older
        // points arriving doesn't move them backwards
        var newest = added[^1];
        if (newestBefore is null || newest.Timestamp > newestBefore)
        {
            await hub.Clients
                .Groups(SpectatorGroups.For(ev))
                .SendAsync("LocationUpdate", new
                {
                    eventId = ev.Id,
                    coordinates = new[] { newest.Longitude, newest.Latitude },
                    timestamp = EventEndpoints.FormatUtc(newest.Timestamp),
                    distanceFromStart = newest.DistanceFromStart,
                    currentPaceSecondsPerMile = newest.CurrentPaceSecondsPerMile,
                    averagePaceSecondsPerMile = newest.AveragePaceSecondsPerMile,
                });
        }

        return added.Count;
    }

    private static double? Finite(double? v) => v is { } d && double.IsFinite(d) ? d : null;
}
