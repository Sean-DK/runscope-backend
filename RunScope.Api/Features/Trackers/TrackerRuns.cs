using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RunScope.Api.Features.Routes;
using RunScope.Api.Features.Series;
using RunScope.Api.Hubs;
using RunScope.Core.Data;
using RunScope.Core.Models;
using static RunScope.Api.Features.Events.EventEndpoints;

namespace RunScope.Api.Features.Trackers;

// Turns a tracker's fixes into its run's locations: the same work the phone
// does in useEventHost for a phone run (distance along the course, pace),
// done here instead. What comes out is stored and broadcast exactly like a
// phone's points, so everything downstream - the spectator view, splits,
// replay, records - doesn't know the difference.
//
// Starting and finishing are worked out differently from a phone run. A
// runner with a tracker is likely racing up front, standing right on the
// start line before the gun, so reaching the line can't be what starts the
// clock. Instead a tracker run starts when the runner takes off from near the
// start faster than a jog (6 mph by default) and keeps going, and finishes
// once they've covered the course and slowed below that.
//
// One thing a phone never does: a tracker that loses signal keeps its fixes
// and sends them later, after newer ones. Those are slotted into place and
// the run is worked out again from there, rather than thrown away.
public sealed class TrackerRuns(IHubContext<SpectatorHub> hub, IOptions<TrackerOptions> options, ILogger<TrackerRuns> log)
{
    private const double Mile = RunSplitStore.Mile;
    private const double MphToMetersPerSecond = Mile / 3600;

    // Same as the phone's finish gate: most of the course has to be covered
    private const double FinishDistanceThreshold = 0.98;

    // Two fixes further apart than this aren't used to work out a speed
    // between them, or when the runner took off
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(30);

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
        if (last is not null && ev.StartedAt is { } startedAt && incoming[0].Time > last.Timestamp)
        {
            // The usual case once the run's going: everything's newer than
            // what's stored, so only what the pace window needs is loaded
            var since = last.Timestamp >= startedAt ? startedAt : DateTime.MinValue;
            var nearby = last.DistanceFromStart - Mile - 1;
            stored = await db.EventLocations
                .Where(l => l.EventId == ev.Id && l.Timestamp >= since && l.DistanceFromStart >= nearby)
                .OrderBy(l => l.Timestamp)
                .ToListAsync(ct);
        }
        else
        {
            // Before the start (watching for it takes the runner's recent
            // movements), or some came in late: the whole run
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
                SpeedMetersPerSecond = f.SpeedKph / 3.6,
            })
            .ToList();
        if (added.Count == 0) return;

        var all = stored.Concat(added).OrderBy(l => l.Timestamp).ToList();
        var geometry = Geometry(ev.Route);
        var o = options.Value;
        RunWalk NewWalk() => new(ev, geometry, o);

        // Points before the first new fix were worked out already: they just
        // carry the state forward. The new fix and everything after it is
        // worked out. A start, once it's certain, dates back to when the
        // runner took off, so from there it's all worked out again.
        var wasStarted = ev.StartedAt is not null;
        var walk = NewWalk();
        var from = all.IndexOf(added[0]);
        var stepFrom = from;
        var end = all.Count;
        var i = 0;
        while (i < all.Count)
        {
            var result = i < stepFrom ? walk.Replay(all[i]) : walk.Step(all[i]);
            if (result == Crossed.Finish) { end = i + 1; break; }
            if (result == Crossed.Start)
            {
                var j = all.FindIndex(l => l.Timestamp >= ev.StartedAt!.Value);
                walk = NewWalk();
                for (var k = 0; k < j; k++) walk.Replay(all[k]);
                stepFrom = Math.Min(stepFrom, j);
                i = j;
                continue;
            }
            i++;
        }

        // Anything after the finish isn't part of the run
        var cutoff = all[end - 1].Timestamp;
        var kept = added.Where(l => l.Timestamp <= cutoff).ToList();
        db.EventLocations.AddRange(kept);

        var lastTime = last?.Timestamp ?? DateTime.MinValue;
        var fresh = kept.Where(l => l.Timestamp > lastTime).ToList();
        // Points spectators already have were changed: late ones slotted in
        // among them, or a start dated back before them
        var backfilled = kept.Count > fresh.Count || stepFrom < from;
        var started = !wasStarted && ev.StartedAt is not null;
        var finished = ev.Status == EventStatus.Finished;

        if (started) log.LogInformation("Tracker run {EventId} started at {Time:O}", ev.Id, ev.StartedAt);
        if (finished) log.LogInformation("Tracker run {EventId} finished at {Time:O}", ev.Id, ev.FinishedAt);
        if (backfilled) log.LogInformation("Tracker run {EventId}: earlier points worked out again", ev.Id);

        await db.SaveChangesAsync(ct);

        var groups = SpectatorGroups.For(ev);
        if (started && !finished) await CommitStatusAsync(db, hub, ev);
        foreach (var location in fresh)
            await hub.Clients.Groups(groups).SendAsync("LocationUpdate", LocationUpdateMessage(ev, location), ct);
        // Spectators fetch the track again to pick up what changed
        if (backfilled)
            await hub.Clients.Groups(groups).SendAsync("LocationsBackfilled", new { eventId = ev.Id }, ct);
        if (finished) await CommitStatusAsync(db, hub, ev);
    }

    private RouteGeometry Geometry(Core.Models.Route route) =>
        _geometry.GetOrAdd((route.Id, route.UpdatedAt), _ => RouteGeometry.For(route));

    private enum Crossed { Nothing, Start, Finish }

    // Walks a run's points in time order, the way the phone handles each new position
    private sealed class RunWalk(Event ev, RouteGeometry geometry, TrackerOptions options)
    {
        private readonly (double Lng, double Lat)? _startLine = StartLine(ev.Route!);
        private readonly double _total = ev.Route!.TotalDistance;
        private readonly double _moving = options.MovingSpeedMph * MphToMetersPerSecond;

        private EventLocation? _prev;
        private double _maxDistance;
        // The rolling mile behind the runner, for their current pace
        private readonly List<(DateTime Time, double Distance)> _window = [];

        // Before the start: the first fix that had the runner moving, and how
        // far along the course they were, while it's still being seen whether
        // they keep going
        private (EventLocation Point, double Along)? _takeoff;

        // The last minute of fixes before the start, to look back through for
        // where the runner was standing when they set off
        private readonly List<EventLocation> _waiting = [];
        private static readonly TimeSpan WaitingWindow = TimeSpan.FromMinutes(1);

        // GPS wander allowed for when deciding someone was standing still
        private const double StillTolerance = 3;

        // When they reached the end of the course, if they have
        private DateTime? _reachedEnd;

        // A point that's already been worked out: carries its numbers forward.
        // Start when watching for the start shows it's under way.
        public Crossed Replay(EventLocation point)
        {
            var started = WatchForStart(point);
            EnterPhase(point);
            var before = _maxDistance;
            _maxDistance = Math.Max(_maxDistance, point.DistanceFromStart);
            NoteEnd(point, before, _maxDistance);
            Push(point.Timestamp, _maxDistance);
            _prev = point;
            return started ? Crossed.Start : Crossed.Nothing;
        }

        // Works a point out
        public Crossed Step(EventLocation point)
        {
            if (WatchForStart(point))
            {
                _prev = point;
                return Crossed.Start;
            }
            EnterPhase(point);

            var before = _maxDistance;
            var projected = geometry.Coordinates.Count > 1
                ? geometry.Project((point.Longitude, point.Latitude), _maxDistance)
                : 0;
            var distance = Math.Max(projected, _maxDistance);
            _maxDistance = distance;
            NoteEnd(point, before, distance);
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

            var finished = WatchForFinish(point);
            _prev = point;
            return finished ? Crossed.Finish : Crossed.Nothing;
        }

        // Taking off: faster than a jog, near the start line. It's only a start
        // once they've kept that up for a stretch of the course, so strides
        // before the gun don't count; then it dates back to the takeoff.
        private bool WatchForStart(EventLocation point)
        {
            if (ev.StartedAt is not null || ev.Status != EventStatus.Pending || _startLine is not { } line)
                return false;

            var waiting = new List<EventLocation>(_waiting);
            _waiting.Add(point);
            // Kept from a minute before the takeoff while it's being seen
            // whether they keep going, however long that takes
            var keepFrom = (_takeoff?.Point.Timestamp ?? point.Timestamp) - WaitingWindow;
            _waiting.RemoveAll(p => p.Timestamp < keepFrom);

            if (Speed(_prev, point) is not { } speed) return false;
            if (speed <= _moving)
            {
                _takeoff = null;
                return false;
            }

            var along = geometry.Coordinates.Count > 1 ? geometry.Project((point.Longitude, point.Latitude), 0) : 0;
            if (_takeoff is not { } takeoff)
            {
                if (RouteGeometry.Haversine((point.Longitude, point.Latitude), line) <= options.StartZoneMeters)
                    _takeoff = (point, along);
                return false;
            }

            var gone = along - takeoff.Along;
            if (gone < options.StartConfirmMeters) return false;

            var pace = gone / (point.Timestamp - takeoff.Point.Timestamp).TotalSeconds;
            ev.Status = EventStatus.Active;
            ev.StartedAt = TookOffAt(takeoff.Point, waiting, pace);
            return true;
        }

        // When they set off, running at `speed` to reach the first fix that had
        // them moving. Looking back from it, the latest fix nearer to it than
        // they'd have been running at that speed all along is where they were
        // still standing; they set off as long before that first moving fix as
        // covering the ground from there takes. (The fix just before often has
        // them moving already, partway through the gap.)
        private static DateTime TookOffAt(EventLocation moving, List<EventLocation> earlier, double speed)
        {
            if (speed <= 0) return moving.Timestamp;
            var to = (moving.Longitude, moving.Latitude);
            for (var i = earlier.Count - 1; i >= 0; i--)
            {
                var p = earlier[i];
                if (p.Timestamp >= moving.Timestamp) continue;
                var seconds = (moving.Timestamp - p.Timestamp).TotalSeconds;
                if (seconds > MaxGap.TotalSeconds * 2) break;
                var apart = RouteGeometry.Haversine((p.Longitude, p.Latitude), to);
                if (apart < speed * seconds - StillTolerance)
                {
                    var at = moving.Timestamp - TimeSpan.FromSeconds(apart / speed);
                    return at < p.Timestamp ? p.Timestamp : at;
                }
            }
            return moving.Timestamp;
        }

        // Over: most of the course covered and slowed below a jog, so a drink
        // station partway round doesn't end it. The finish is when they reached
        // the end of the course, or if the course as mapped comes up a little
        // short of where they ran, when they slowed down.
        private bool WatchForFinish(EventLocation point)
        {
            if (ev.StartedAt is not { } started || point.Timestamp < started || ev.Status != EventStatus.Active)
                return false;
            if (_total > 0 && _maxDistance < _total * FinishDistanceThreshold) return false;
            if (Speed(_prev, point) is not { } speed || speed >= _moving) return false;

            var slowed = _prev is null ? point.Timestamp : _prev.Timestamp + (point.Timestamp - _prev.Timestamp) / 2;
            var finishedAt = _reachedEnd ?? slowed;
            ev.Status = EventStatus.Finished;
            ev.FinishedAt = finishedAt < started ? started : finishedAt;
            return true;
        }

        private void NoteEnd(EventLocation point, double before, double after)
        {
            var end = geometry.Length - 1;
            if (_reachedEnd is not null || end <= 0 || after < end) return;
            if (ev.StartedAt is not { } s || point.Timestamp < s) return;
            if (_prev is null || _prev.Timestamp < s || after <= before)
            {
                _reachedEnd = point.Timestamp;
                return;
            }
            // Past the end of the course, distance stops at it: how far they
            // actually went says better how far through the gap they got there
            var travelled = Math.Max(after - before,
                RouteGeometry.Haversine((_prev.Longitude, _prev.Latitude), (point.Longitude, point.Latitude)));
            var frac = Math.Clamp((end - before) / travelled, 0, 1);
            _reachedEnd = _prev.Timestamp + (point.Timestamp - _prev.Timestamp) * frac;
        }

        // The tracker's own GPS speed, or worked out from the last fix if it didn't give one
        private static double? Speed(EventLocation? prev, EventLocation point)
        {
            if (point.SpeedMetersPerSecond is { } reported) return reported;
            if (prev is null) return null;
            var seconds = (point.Timestamp - prev.Timestamp).TotalSeconds;
            if (seconds <= 0 || seconds > MaxGap.TotalSeconds) return null;
            return RouteGeometry.Haversine((prev.Longitude, prev.Latitude), (point.Longitude, point.Latitude)) / seconds;
        }

        // The start begins the run's distance and pace afresh, like the phone's reset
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

        private static (double Lng, double Lat)? StartLine(Core.Models.Route route)
        {
            var first = route.Waypoints.OrderBy(w => w.Order).FirstOrDefault();
            return first is null ? null : (first.Longitude, first.Latitude);
        }
    }
}
