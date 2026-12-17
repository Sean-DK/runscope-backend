using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RunScope.Api.Features.Routes;
using RunScope.Api.Features.Series;
using RunScope.Api.Hubs;
using RunScope.Core.Data;
using RunScope.Core.Models;
using static RunScope.Api.Features.Events.EventEndpoints;

namespace RunScope.Api.Features.Trackers;

// Turns a tracker's fixes into its run's locations: the same work the phone
// does in useEventHost for a phone run (distance along the course, pace, the
// start and finish lines), done here instead. What comes out is stored and
// broadcast exactly like a phone's points, so everything downstream - the
// spectator view, splits, replay, records - doesn't know the difference.
//
// One thing a phone never does: a tracker that loses signal keeps its fixes
// and sends them later, after newer ones. Those are slotted into place and
// the run is worked out again from there, rather than thrown away.
public sealed class TrackerRuns(IHubContext<SpectatorHub> hub, ILogger<TrackerRuns> log)
{
    private const double Mile = RunSplitStore.Mile;

    // Same as the phone's geofences
    private const double LineRadiusMeters = 10;
    private const double FinishDistanceThreshold = 0.98;

    // Two fixes further apart than this can't be joined up to find where
    // the runner crossed a line, only checked on their own
    private static readonly TimeSpan MaxCrossingGap = TimeSpan.FromMinutes(2);

    // Fixes stamped further ahead than this are a confused clock
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(2);

    // One message at a time per tracker, so a reconnect can't interleave two
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    private readonly ConcurrentDictionary<(Guid, DateTime), RouteGeometry> _geometry = new();

    public async Task IngestAsync(RunScopeDbContext db, Tracker tracker, IReadOnlyList<TrackerFix> fixes, CancellationToken ct)
    {
        if (fixes.Count == 0) return;

        var gate = _locks.GetOrAdd(tracker.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await IngestLockedAsync(db, tracker, fixes, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task IngestLockedAsync(RunScopeDbContext db, Tracker tracker, IReadOnlyList<TrackerFix> fixes, CancellationToken ct)
    {
        var ev = await db.Events
            .Include(e => e.Route!).ThenInclude(r => r.Waypoints)
            .Include(e => e.Route!).ThenInclude(r => r.Segments)
            .Where(e =>
                e.TrackerId == tracker.Id &&
                e.UserId == tracker.UserId &&
                e.TrackingSource == TrackingSource.Tracker &&
                (e.Status == EventStatus.Pending || e.Status == EventStatus.Active))
            .OrderByDescending(e => e.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (ev?.Route is null) return;

        // Fixes from before the run was set up aren't part of it. A fix with no
        // accuracy is the tracker repeating its last known position.
        var tooLate = DateTime.UtcNow + MaxClockSkew;
        var incoming = fixes
            .Where(f => f.Time >= ev.CreatedAt && f.Time <= tooLate && f.Hdop is not 0)
            .GroupBy(f => f.Time)
            .Select(g => g.First())
            .OrderBy(f => f.Time)
            .ToList();
        if (incoming.Count == 0) return;

        var last = await db.EventLocations
            .Where(l => l.EventId == ev.Id)
            .OrderByDescending(l => l.Timestamp)
            .FirstOrDefaultAsync(ct);

        List<EventLocation> stored;
        if (last is null)
        {
            stored = [];
        }
        else if (incoming[0].Time > last.Timestamp)
        {
            // The usual case: everything's newer than what's stored, so only
            // what the pace window and the line checks need is loaded
            var since = ev.StartedAt is { } s && last.Timestamp >= s ? s : DateTime.MinValue;
            var nearby = last.DistanceFromStart - Mile - 1;
            stored = await db.EventLocations
                .Where(l => l.EventId == ev.Id && l.Timestamp >= since && l.DistanceFromStart >= nearby)
                .OrderBy(l => l.Timestamp)
                .ToListAsync(ct);
        }
        else
        {
            // Some came in late: the whole run, to fit them in
            stored = await db.EventLocations
                .Where(l => l.EventId == ev.Id)
                .OrderBy(l => l.Timestamp)
                .ToListAsync(ct);
        }

        var storedTimes = stored.Select(l => l.Timestamp).ToHashSet();
        var added = incoming
            .Where(f => !storedTimes.Contains(f.Time))
            .Select(f => new EventLocation
            {
                Id = Guid.NewGuid(),
                EventId = ev.Id,
                Longitude = f.Longitude,
                Latitude = f.Latitude,
                Timestamp = f.Time,
            })
            .ToList();
        if (added.Count == 0) return;

        var all = stored.Concat(added).OrderBy(l => l.Timestamp).ToList();
        var walk = new RunWalk(ev, Geometry(ev.Route));

        // Picks up where things stood just before the first new fix...
        var from = all.IndexOf(added[0]);
        for (var i = 0; i < from; i++) walk.Replay(all[i]);

        // ...then works out it and everything after it
        var wasStarted = ev.StartedAt is not null;
        var end = all.Count;
        for (var i = from; i < all.Count; i++)
        {
            if (walk.Step(all[i])) { end = i + 1; break; }
        }

        // Anything after the finish line isn't part of the run
        var cutoff = all[end - 1].Timestamp;
        var kept = added.Where(l => l.Timestamp <= cutoff).ToList();
        db.EventLocations.AddRange(kept);

        var lastTime = last?.Timestamp ?? DateTime.MinValue;
        var fresh = kept.Where(l => l.Timestamp > lastTime).ToList();
        var backfilled = kept.Count > fresh.Count;
        var started = !wasStarted && ev.StartedAt is not null;
        var finished = ev.Status == EventStatus.Finished;

        if (started) log.LogInformation("Tracker run {EventId} crossed the start at {Time:O}", ev.Id, ev.StartedAt);
        if (finished) log.LogInformation("Tracker run {EventId} crossed the finish at {Time:O}", ev.Id, ev.FinishedAt);
        if (backfilled) log.LogInformation("Tracker run {EventId}: {Count} late fixes slotted in", ev.Id, kept.Count - fresh.Count);

        await db.SaveChangesAsync(ct);

        var groups = SpectatorGroups.For(ev);
        if (started && !finished) await CommitStatusAsync(db, hub, ev);
        foreach (var location in fresh)
            await hub.Clients.Groups(groups).SendAsync("LocationUpdate", LocationUpdateMessage(ev, location), ct);
        // Spectators fetch the track again to pick up what was filled in
        if (backfilled)
            await hub.Clients.Groups(groups).SendAsync("LocationsBackfilled", new { eventId = ev.Id }, ct);
        if (finished) await CommitStatusAsync(db, hub, ev);
    }

    private RouteGeometry Geometry(Core.Models.Route route) =>
        _geometry.GetOrAdd((route.Id, route.UpdatedAt), _ => RouteGeometry.For(route));

    // Walks a run's points in time order, the way the phone handles each new position
    private sealed class RunWalk(Event ev, RouteGeometry geometry)
    {
        private readonly (double Lng, double Lat)? _startLine = Line(ev.Route!, first: true);
        private readonly (double Lng, double Lat)? _finishLine = Line(ev.Route!, first: false);
        private readonly double _total = ev.Route!.TotalDistance;

        private EventLocation? _prev;
        private double _maxDistance;
        // The rolling mile behind the runner, for their current pace
        private readonly List<(DateTime Time, double Distance)> _window = [];

        // A point that's already been worked out: just carries its numbers forward
        public void Replay(EventLocation point)
        {
            EnterPhase(point);
            _maxDistance = Math.Max(_maxDistance, point.DistanceFromStart);
            Push(point.Timestamp, _maxDistance);
            _prev = point;
        }

        // Works a point out. True when it's the one that crossed the finish.
        public bool Step(EventLocation point)
        {
            if (ev.StartedAt is null && ev.Status == EventStatus.Pending &&
                _startLine is { } start && Crossing(_prev, point, start) is { } startedAt)
            {
                ev.Status = EventStatus.Active;
                ev.StartedAt = startedAt;
            }
            EnterPhase(point);

            var projected = geometry.Coordinates.Count > 1
                ? geometry.Project((point.Longitude, point.Latitude), _maxDistance)
                : 0;
            var distance = Math.Max(projected, _maxDistance);
            _maxDistance = distance;
            Push(point.Timestamp, distance);

            double? currentPace = null;
            var oldest = _window[0];
            if (_window.Count > 1 && distance - oldest.Distance > 0)
                currentPace = (point.Timestamp - oldest.Time).TotalSeconds / (distance - oldest.Distance) * Mile;

            double? averagePace = null;
            if (ev.StartedAt is { } s && point.Timestamp > s && distance > 0)
                averagePace = (point.Timestamp - s).TotalSeconds / distance * Mile;

            point.DistanceFromStart = distance;
            point.CurrentPaceSecondsPerMile = currentPace;
            point.AveragePaceSecondsPerMile = averagePace;

            var crossedFinish = false;
            if (ev.StartedAt is { } started && point.Timestamp >= started &&
                ev.Status == EventStatus.Active && _finishLine is { } finish &&
                (_total <= 0 || _maxDistance >= _total * FinishDistanceThreshold) &&
                Crossing(_prev, point, finish) is { } finishedAt && finishedAt >= started)
            {
                ev.Status = EventStatus.Finished;
                ev.FinishedAt = finishedAt;
                crossedFinish = true;
            }

            _prev = point;
            return crossedFinish;
        }

        // Crossing the start begins the run's distance and pace afresh, like the phone's reset
        private void EnterPhase(EventLocation point)
        {
            if (ev.StartedAt is { } s && point.Timestamp >= s && (_prev is null || _prev.Timestamp < s))
            {
                _maxDistance = 0;
                _window.Clear();
            }
        }

        private void Push(DateTime time, double distance)
        {
            _window.Add((time, distance));
            _window.RemoveAll(w => distance - w.Distance > Mile);
        }

        // When the runner passed within the line's radius: the phone checks each
        // position on its own, but a tracker's fixes are a few seconds apart, so
        // the stretch between two of them is checked and the moment interpolated
        private static DateTime? Crossing(EventLocation? prev, EventLocation point, (double Lng, double Lat) line)
        {
            var b = (point.Longitude, point.Latitude);
            if (prev is null || point.Timestamp - prev.Timestamp > MaxCrossingGap)
                return RouteGeometry.Haversine(b, line) <= LineRadiusMeters ? point.Timestamp : null;

            // Longitude squeezed to scale so "closest" means closest on the ground
            var k = Math.Cos(line.Lat * Math.PI / 180);
            var a = (prev.Longitude, prev.Latitude);
            var t = RouteGeometry.ClosestFraction((line.Lng * k, line.Lat), (a.Longitude * k, a.Latitude), (b.Longitude * k, b.Latitude));
            var closest = RouteGeometry.Lerp(a, b, t);
            if (RouteGeometry.Haversine(closest, line) > LineRadiusMeters) return null;
            return prev.Timestamp + (point.Timestamp - prev.Timestamp) * t;
        }

        private static (double Lng, double Lat)? Line(Core.Models.Route route, bool first)
        {
            var waypoints = route.Waypoints.OrderBy(w => w.Order).ToList();
            if (waypoints.Count == 0) return null;
            var w = first ? waypoints[0] : waypoints[^1];
            return (w.Longitude, w.Latitude);
        }
    }
}
