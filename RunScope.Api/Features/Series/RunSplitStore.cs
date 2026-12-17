using Microsoft.EntityFrameworkCore;
using RunScope.Core.Data;
using RunScope.Core.Models;

namespace RunScope.Api.Features.Series;

// Works out a run's mile and kilometer splits and saves them, so an event's
// fastest splits (what makes a split gold) are a quick query. Mirrors the
// frontend's computeSplits: boundary crossings are interpolated between points.
public static class RunSplitStore
{
    public const double Mile = 1609.344;
    public const double Kilometer = 1000;

    // Leftover distance at the end of a run shorter than this isn't its own split
    private const double MinFinalSplitMeters = 30;

    public static readonly EventStatus[] DoneStatuses = [EventStatus.Finished, EventStatus.Ended, EventStatus.Cancelled];

    public record TrackPoint(double Seconds, double Meters);

    public record ComputedSplit(int Index, double DistanceMeters, double Seconds, bool IsFull);

    // `track` starts at (0, 0) and only moves forward. `includeFinal` adds the
    // short last leg once the run is over (e.g. the 0.2 of a marathon).
    public static List<ComputedSplit> Compute(IReadOnlyList<TrackPoint> track, double unit, bool includeFinal)
    {
        var splits = new List<ComputedSplit>();
        if (track.Count < 2) return splits;

        var boundary = unit;
        var lastCross = 0.0;
        for (var i = 1; i < track.Count; i++)
        {
            var a = track[i - 1];
            var b = track[i];
            while (b.Meters >= boundary)
            {
                var frac = b.Meters > a.Meters ? (boundary - a.Meters) / (b.Meters - a.Meters) : 1;
                var cross = a.Seconds + (b.Seconds - a.Seconds) * frac;
                splits.Add(new ComputedSplit(splits.Count + 1, unit, cross - lastCross, true));
                lastCross = cross;
                boundary += unit;
            }
        }

        var last = track[^1];
        var remainder = last.Meters - (boundary - unit);
        if (includeFinal && remainder >= MinFinalSplitMeters)
            splits.Add(new ComputedSplit(splits.Count + 1, remainder, last.Seconds - lastCross, false));

        return splits;
    }

    // A manual run's track: a point at the end of each entered split
    public static List<TrackPoint> TrackFromSplits(IReadOnlyList<double> splitSeconds, double unit, double distance)
    {
        var track = new List<TrackPoint> { new(0, 0) };
        double t = 0;
        for (var i = 0; i < splitSeconds.Count; i++)
        {
            t += splitSeconds[i];
            track.Add(new TrackPoint(t, Math.Min(distance, (i + 1) * unit)));
        }
        return track;
    }

    // Rebuilds a tracked run's splits from its GPS points
    public static async Task SaveTrackedAsync(RunScopeDbContext db, Event ev)
    {
        if (ev.IsManual) return;

        var track = new List<TrackPoint> { new(0, 0) };
        if (ev.StartedAt is { } started)
        {
            var finished = ev.FinishedAt;
            var cutoff = finished ?? ev.EndedAt ?? DateTime.MaxValue;

            var points = await db.EventLocations
                .AsNoTracking()
                .Where(l => l.EventId == ev.Id && l.Timestamp > started && l.Timestamp <= cutoff)
                .OrderBy(l => l.Timestamp)
                .Select(l => new { l.Timestamp, l.DistanceFromStart })
                .ToListAsync();

            // Distance only ever goes forward - ignore any GPS wobble backwards
            var maxD = 0.0;
            foreach (var p in points)
            {
                maxD = Math.Max(maxD, p.DistanceFromStart);
                track.Add(new TrackPoint((p.Timestamp - started).TotalSeconds, maxD));
            }

            // Crossing the finish line means the whole course is done
            if (finished is { } f)
            {
                var routeDistance = ev.Route?.TotalDistance
                    ?? await db.Routes.Where(r => r.Id == ev.RouteId).Select(r => r.TotalDistance).FirstOrDefaultAsync();
                var last = track[^1];
                track.Add(new TrackPoint(Math.Max((f - started).TotalSeconds, last.Seconds), Math.Max(last.Meters, routeDistance)));
            }
        }

        var over = ev.FinishedAt is not null || ev.EndedAt is not null;
        await ReplaceAsync(db, ev, track, over);
    }

    // Saves both units' splits from a track, replacing whatever was there
    public static async Task ReplaceAsync(RunScopeDbContext db, Event ev, IReadOnlyList<TrackPoint> track, bool includeFinal)
    {
        await db.RunSplits.Where(s => s.EventId == ev.Id).ExecuteDeleteAsync();

        foreach (var (unit, meters) in new[] { (SplitUnit.Mile, Mile), (SplitUnit.Kilometer, Kilometer) })
        {
            foreach (var s in Compute(track, meters, includeFinal))
            {
                db.RunSplits.Add(new RunSplit
                {
                    Id = Guid.NewGuid(),
                    EventId = ev.Id,
                    Unit = unit,
                    Index = s.Index,
                    DistanceMeters = s.DistanceMeters,
                    Seconds = s.Seconds,
                    IsFull = s.IsFull,
                });
            }
        }

        ev.SplitsComputedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    // Runs that ended before splits were saved (or before this existed) get them now
    public static async Task EnsureAsync(RunScopeDbContext db, IEnumerable<Guid> eventIds)
    {
        var ids = eventIds.ToList();
        var missing = await db.Events
            .Where(e => ids.Contains(e.Id) && !e.IsManual && e.SplitsComputedAt == null &&
                        e.StartedAt != null && DoneStatuses.Contains(e.Status))
            .Include(e => e.Route)
            .ToListAsync();

        foreach (var ev in missing) await SaveTrackedAsync(db, ev);
    }

    // How close a Custom event's distance has to be to another's to compare them
    public const double CustomDistanceTolerance = 0.01;

    // The fastest full split in any earlier run of the same type of event
    // (every half marathon, say), in each unit. Null when there's nothing to
    // beat - the first run of a type has no golds, and Training never does.
    public static async Task<(double? Mile, double? Kilometer)> RecordsBeforeAsync(RunScopeDbContext db, Event ev)
    {
        var series = await db.EventSeries
            .Where(s => s.Id == ev.SeriesId)
            .Select(s => new { s.UserId, s.Type, s.CustomDistanceMeters })
            .FirstOrDefaultAsync();
        if (series is null || series.Type == EventType.Training) return (null, null);

        var sameType = db.EventSeries.Where(s => s.UserId == series.UserId && s.Type == series.Type);
        if (series.Type == EventType.Custom)
        {
            var d = series.CustomDistanceMeters ?? 0;
            var (lo, hi) = (d * (1 - CustomDistanceTolerance), d * (1 + CustomDistanceTolerance));
            sameType = sameType.Where(s => s.CustomDistanceMeters >= lo && s.CustomDistanceMeters <= hi);
        }
        var seriesIds = sameType.Select(s => s.Id);

        var runDate = ev.StartedAt ?? ev.CreatedAt;
        var priorIds = await db.Events
            .Where(e => seriesIds.Contains(e.SeriesId) && e.Id != ev.Id && e.StartedAt != null &&
                        e.StartedAt < runDate && DoneStatuses.Contains(e.Status))
            .Select(e => e.Id)
            .ToListAsync();

        if (priorIds.Count == 0) return (null, null);
        await EnsureAsync(db, priorIds);
        return await FastestSplitsAsync(db, priorIds);
    }

    // The fastest full split across these runs, per unit, leaving out any
    // split that runs through a stretch the runner marked as bad data
    public static async Task<(double? Mile, double? Kilometer)> FastestSplitsAsync(RunScopeDbContext db, IReadOnlyCollection<Guid> runIds)
    {
        if (runIds.Count == 0) return (null, null);

        var splits = await db.RunSplits
            .AsNoTracking()
            .Where(s => runIds.Contains(s.EventId) && s.IsFull)
            .Select(s => new { s.EventId, s.Unit, s.Index, s.DistanceMeters, s.Seconds })
            .ToListAsync();
        var flags = (await db.SplitFlags
            .AsNoTracking()
            .Where(f => runIds.Contains(f.EventId))
            .ToListAsync())
            .ToLookup(f => f.EventId);

        double? Fastest(SplitUnit unit) => splits
            .Where(s => s.Unit == unit)
            .Where(s =>
            {
                var start = (s.Index - 1) * MetersPer(unit);
                return !IsFlagged(start, start + s.DistanceMeters, flags[s.EventId]);
            })
            .Select(s => (double?)s.Seconds)
            .Min();

        return (Fastest(SplitUnit.Mile), Fastest(SplitUnit.Kilometer));
    }

    public static double MetersPer(SplitUnit unit) => unit == SplitUnit.Mile ? Mile : Kilometer;

    // A split counts as flagged if it shares any real ground with a marked stretch.
    // The meter of slack keeps a stretch from catching the splits either side of it.
    public static bool IsFlagged(double start, double end, IEnumerable<SplitFlag> flags) =>
        flags.Any(f => f.StartMeters < end - 1 && f.EndMeters > start + 1);
}
