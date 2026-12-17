using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RunScope.Core.Data;
using RunScope.Core.Models;
using static RunScope.Api.Features.Events.EventEndpoints;

namespace RunScope.Api.Features.Series;

// A runner's events (e.g. Akron Marathon) and the runs filed under them.
// In code these are "series" since Event already means a single run.
public static class SeriesEndpoints
{
    public static void MapSeriesEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/series").RequireAuthorization();

        // GET /api/series — the runner's events, most recently run first
        group.MapGet("/", async (HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var series = await db.EventSeries
                .Where(s => s.UserId == userId)
                .Select(s => new
                {
                    s.Id,
                    s.Name,
                    s.Type,
                    s.CustomDistanceMeters,
                    s.CreatedAt,
                    Runs = s.Runs
                        .Where(r => RunSplitStore.DoneStatuses.Contains(r.Status))
                        .Select(r => new RunRow(r.StartedAt, r.CreatedAt, r.FinishedAt, r.Route != null ? r.Route.TotalDistance : r.DistanceMeters))
                        .ToList(),
                })
                .ToListAsync();

            return Results.Ok(series
                .Select(s => new
                {
                    id = s.Id,
                    name = s.Name,
                    type = s.Type.ToString(),
                    customDistanceMeters = s.CustomDistanceMeters,
                    runCount = s.Runs.Count,
                    bestSeconds = s.Runs.Select(FinishSeconds).Where(t => t is not null).Min(),
                    lastRunAt = FormatUtc(s.Runs.Select(r => (DateTime?)(r.StartedAt ?? r.CreatedAt)).Max()),
                    totalDistanceMeters = s.Runs.Sum(r => r.Distance ?? 0),
                    sortKey = s.Runs.Select(r => (DateTime?)(r.StartedAt ?? r.CreatedAt)).Max() ?? s.CreatedAt,
                })
                .OrderByDescending(s => s.sortKey)
                .Select(s => new { s.id, s.name, s.type, s.customDistanceMeters, s.runCount, s.bestSeconds, s.lastRunAt, s.totalDistanceMeters }));
        });

        // GET /api/series/{id} — every run of one event, newest first
        group.MapGet("/{id:guid}", async (Guid id, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var series = await db.EventSeries.FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);
            if (series is null) return Results.NotFound();

            var runs = await db.Events
                .Where(e => e.SeriesId == id && RunSplitStore.DoneStatuses.Contains(e.Status))
                .Include(e => e.Route)
                .ToListAsync();

            await RunSplitStore.EnsureAsync(db, runs.Select(r => r.Id));
            var (fastestMile, fastestKm) = await RunSplitStore.FastestSplitsAsync(db, runs.Select(r => r.Id).ToList());

            return Results.Ok(new
            {
                id = series.Id,
                name = series.Name,
                type = series.Type.ToString(),
                customDistanceMeters = series.CustomDistanceMeters,
                bestSeconds = runs.Select(r => FinishSeconds(ToRow(r))).Where(t => t is not null).Min(),
                fastestSplit = new
                {
                    mile = fastestMile,
                    kilometer = fastestKm,
                },
                runs = runs
                    .OrderByDescending(r => r.StartedAt ?? r.CreatedAt)
                    .Select(r => new
                    {
                        id = r.Id,
                        isManual = r.IsManual,
                        date = FormatUtc(r.StartedAt ?? r.CreatedAt),
                        status = r.Status.ToString(),
                        cancelReason = r.CancelReason?.ToString(),
                        routeId = r.RouteId,
                        routeName = r.Route?.Name,
                        distanceMeters = r.Route?.TotalDistance ?? r.DistanceMeters,
                        finishSeconds = FinishSeconds(ToRow(r)),
                    }),
            });
        });

        // POST /api/series — a new, empty event (e.g. to add past runs to)
        group.MapPost("/", async ([FromBody] SeriesRequest request, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var name = CleanName(request.Name);
            if (name is null) return Results.BadRequest("Give the event a name.");

            var (series, error) = await ResolveSeriesAsync(db, userId.Value, null,
                new NewSeries(name, request.Type, request.CustomDistanceMeters), null);
            if (error is not null) return Results.BadRequest(error);
            await db.SaveChangesAsync();
            return Results.Ok(ToSummary(series!));
        });

        // PATCH /api/series/{id} — rename, or change what type of event it is
        group.MapPatch("/{id:guid}", async (Guid id, [FromBody] SeriesRequest request, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var series = await db.EventSeries.FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);
            if (series is null) return Results.NotFound();

            if (request.Name is not null)
            {
                var name = CleanName(request.Name);
                if (name is null) return Results.BadRequest("Give the event a name.");
                if (await db.EventSeries.AnyAsync(s => s.UserId == userId && s.Id != id && s.Name == name))
                    return Results.Conflict("You already have an event with that name. Move its runs here instead.");
                series.Name = name;
            }

            if (request.Type is { } type)
            {
                var error = TypeError(type, request.CustomDistanceMeters);
                if (error is not null) return Results.BadRequest(error);
                series.Type = type;
                series.CustomDistanceMeters = type == EventType.Custom ? request.CustomDistanceMeters : null;
            }

            series.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return Results.Ok(ToSummary(series));
        });

        // DELETE /api/series/{id} — soft-deletes the event and every run in it
        group.MapDelete("/{id:guid}", async (Guid id, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var series = await db.EventSeries.FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);
            if (series is null) return Results.NotFound();

            if (await db.Events.AnyAsync(e => e.SeriesId == id && !RunSplitStore.DoneStatuses.Contains(e.Status)))
                return Results.Conflict("One of this event's runs is still going. End it before deleting the event.");

            // One timestamp for the lot, so they could be brought back together
            var now = DateTime.UtcNow;
            await db.Events.Where(e => e.SeriesId == id).ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, now));
            series.DeletedAt = now;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        // POST /api/series/{id}/runs — add a past run that wasn't tracked live,
        // from a watch or chip time. Splits are optional; without them it's just a time.
        group.MapPost("/{id:guid}/runs", async (Guid id, [FromBody] AddRunRequest request, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var series = await db.EventSeries.FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);
            if (series is null) return Results.NotFound();

            if (request.DistanceMeters is not (> 0 and < 1_000_000))
                return Results.BadRequest("Enter the run's distance.");

            var splitSeconds = request.SplitSeconds ?? [];
            var unit = request.Unit == SplitUnit.Kilometer ? RunSplitStore.Kilometer : RunSplitStore.Mile;
            double finish;
            if (splitSeconds.Length > 0)
            {
                if (splitSeconds.Length != ExpectedSplitCount(request.DistanceMeters, unit))
                    return Results.BadRequest("Enter a time for every split.");
                if (splitSeconds.Any(s => s is not (> 0 and < 86_400)))
                    return Results.BadRequest("Split times need to be more than zero.");
                finish = splitSeconds.Sum();
            }
            else if (request.FinishSeconds is > 0 and < 7 * 86_400)
            {
                finish = request.FinishSeconds.Value;
            }
            else
            {
                return Results.BadRequest("Enter a finish time or split times.");
            }

            var started = DateTime.SpecifyKind(request.Date, DateTimeKind.Utc);
            var finished = started.AddSeconds(finish);
            var ev = new Event
            {
                Id = Guid.NewGuid(),
                UserId = userId.Value,
                SeriesId = series.Id,
                IsManual = true,
                DistanceMeters = request.DistanceMeters,
                EventCode = await GenerateUniqueEventCode(db),
                Status = EventStatus.Ended,
                CreatedAt = started,
                StartedAt = started,
                FinishedAt = finished,
                EndedAt = finished,
            };
            db.Events.Add(ev);
            await db.SaveChangesAsync();

            if (splitSeconds.Length > 0)
            {
                var track = RunSplitStore.TrackFromSplits(splitSeconds, unit, request.DistanceMeters);
                await RunSplitStore.ReplaceAsync(db, ev, track, includeFinal: true);
            }
            else
            {
                ev.SplitsComputedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }

            return Results.Created($"/api/series/runs/{ev.Id}", new { id = ev.Id });
        });

        // GET /api/series/runs/{id} — a manually added run and its splits
        group.MapGet("/runs/{id:guid}", async (Guid id, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var ev = await db.Events
                .Include(e => e.Series)
                .Include(e => e.Splits)
                .FirstOrDefaultAsync(e => e.Id == id && e.UserId == userId && e.IsManual);
            if (ev is null) return Results.NotFound();

            object SplitsFor(SplitUnit unit) => ev.Splits
                .Where(s => s.Unit == unit)
                .OrderBy(s => s.Index)
                .Select(s => new { index = s.Index, distanceMeters = s.DistanceMeters, seconds = s.Seconds, isFull = s.IsFull });

            return Results.Ok(new
            {
                id = ev.Id,
                seriesId = ev.SeriesId,
                seriesName = ev.Series.Name,
                date = FormatUtc(ev.StartedAt),
                distanceMeters = ev.DistanceMeters,
                finishSeconds = FinishSeconds(ToRow(ev)),
                splits = new { mile = SplitsFor(SplitUnit.Mile), kilometer = SplitsFor(SplitUnit.Kilometer) },
            });
        });

        // DELETE /api/events/{id} — soft-deletes a finished run, tracked or added by hand
        app.MapDelete("/api/events/{id:guid}", async (Guid id, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var ev = await db.Events.FirstOrDefaultAsync(e => e.Id == id && e.UserId == userId);
            if (ev is null) return Results.NotFound();
            if (!RunSplitStore.DoneStatuses.Contains(ev.Status))
                return Results.Conflict("This run is still going. End it before deleting it.");

            ev.DeletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return Results.NoContent();
        }).RequireAuthorization();

        // POST /api/events/{id}/split-flags — mark a stretch of a run as bad data
        // (e.g. GPS drift) so splits through it don't count toward gold splits
        app.MapPost("/api/events/{id:guid}/split-flags", async (Guid id, [FromBody] SplitFlagRequest request, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var ev = await db.Events.FirstOrDefaultAsync(e => e.Id == id && e.UserId == userId);
            if (ev is null) return Results.NotFound();
            if (!RunSplitStore.DoneStatuses.Contains(ev.Status))
                return Results.Conflict("Splits can be marked once the run is over.");
            if (request.StartMeters < 0 || request.EndMeters <= request.StartMeters)
                return Results.BadRequest("That isn't a valid stretch of the run.");

            db.SplitFlags.Add(new SplitFlag
            {
                Id = Guid.NewGuid(),
                EventId = id,
                StartMeters = request.StartMeters,
                EndMeters = request.EndMeters,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            return Results.Ok(new { flags = await FlagsForAsync(db, id) });
        }).RequireAuthorization();

        // DELETE /api/events/{id}/split-flags?startMeters=&endMeters= — count a
        // split again: clears every marked stretch it runs through
        app.MapDelete("/api/events/{id:guid}/split-flags", async (Guid id, double startMeters, double endMeters, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            if (!await db.Events.AnyAsync(e => e.Id == id && e.UserId == userId)) return Results.NotFound();

            var flags = await db.SplitFlags.Where(f => f.EventId == id).ToListAsync();
            db.SplitFlags.RemoveRange(flags.Where(f => RunSplitStore.IsFlagged(startMeters, endMeters, [f])));
            await db.SaveChangesAsync();
            return Results.Ok(new { flags = await FlagsForAsync(db, id) });
        }).RequireAuthorization();

        // PATCH /api/events/{id}/series — file a run under a different event.
        // An event left with no runs is tidied away.
        app.MapPatch("/api/events/{id:guid}/series", async (Guid id, [FromBody] MoveRunRequest request, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var ev = await db.Events.FirstOrDefaultAsync(e => e.Id == id && e.UserId == userId);
            if (ev is null) return Results.NotFound();

            if (request.SeriesId is null && CleanName(request.NewSeriesName) is null)
                return Results.BadRequest("Pick an event or name a new one.");

            var (series, error) = await ResolveSeriesAsync(db, userId.Value, request.SeriesId,
                new NewSeries(request.NewSeriesName, request.NewSeriesType, request.NewSeriesCustomDistanceMeters), null);
            if (error is not null) return Results.BadRequest(error);
            if (series is null) return Results.NotFound("Event not found.");

            var oldSeriesId = ev.SeriesId;
            ev.SeriesId = series.Id;
            ev.Series = series;
            await db.SaveChangesAsync();

            if (oldSeriesId != series.Id && !await db.Events.AnyAsync(e => e.SeriesId == oldSeriesId))
                await db.EventSeries.Where(s => s.Id == oldSeriesId)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.DeletedAt, DateTime.UtcNow));

            return Results.Ok(new { seriesId = series.Id, seriesName = series.Name });
        }).RequireAuthorization();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    internal static async Task<List<SplitFlagDto>> FlagsForAsync(RunScopeDbContext db, Guid eventId) =>
        await db.SplitFlags
            .Where(f => f.EventId == eventId)
            .OrderBy(f => f.StartMeters)
            .Select(f => new SplitFlagDto(f.StartMeters, f.EndMeters))
            .ToListAsync();

    // The event a run goes under: one of theirs by id, or by name - reusing an
    // event they already have with that name rather than making a duplicate.
    // A brand new event needs a type. With nothing asked for, the run goes
    // under `fallbackName` (e.g. the route), as Training if that's new too.
    // New events are added to the context; the caller saves.
    // Returns an error message for a bad request; a null series alone means not found.
    internal static async Task<(EventSeries? Series, string? Error)> ResolveSeriesAsync(
        RunScopeDbContext db, Guid userId, Guid? seriesId, NewSeries? asked, string? fallbackName)
    {
        if (seriesId is { } sid)
            return (await db.EventSeries.FirstOrDefaultAsync(s => s.Id == sid && s.UserId == userId), null);

        var askedName = CleanName(asked?.Name);
        var name = askedName ?? CleanName(fallbackName) ?? "My event";
        var existing = await db.EventSeries.FirstOrDefaultAsync(s => s.UserId == userId && s.Name == name);
        if (existing is not null) return (existing, null);

        EventType type;
        if (askedName is not null)
        {
            if (asked!.Type is null) return (null, "Pick what type of event this is.");
            type = asked.Type.Value;
            var error = TypeError(type, asked.CustomDistanceMeters);
            if (error is not null) return (null, error);
        }
        else type = EventType.Training;

        var series = new EventSeries
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Name = name,
            Type = type,
            CustomDistanceMeters = type == EventType.Custom ? asked?.CustomDistanceMeters : null,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.EventSeries.Add(series);
        return (series, null);
    }

    // A Custom event needs its distance, so it can be matched with similar ones
    private static string? TypeError(EventType type, double? customDistance) =>
        type == EventType.Custom && customDistance is not (>= 100 and <= 1_000_000)
            ? "Enter the race distance for a custom event."
            : null;

    private static object ToSummary(EventSeries s) => new
    {
        id = s.Id,
        name = s.Name,
        type = s.Type.ToString(),
        customDistanceMeters = s.CustomDistanceMeters,
    };

    private static string? CleanName(string? name)
    {
        var cleaned = string.Join(' ', (name ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (cleaned.Length == 0) return null;
        return cleaned.Length > 120 ? cleaned[..120] : cleaned;
    }

    // Full splits plus the short last leg, if it's long enough to count
    // (matches the frontend's add-run form)
    private static int ExpectedSplitCount(double distance, double unit)
    {
        var full = (int)Math.Floor(distance / unit + 1e-9);
        return full + (distance - full * unit >= 30 ? 1 : 0);
    }

    private record RunRow(DateTime? StartedAt, DateTime CreatedAt, DateTime? FinishedAt, double? Distance);

    private static RunRow ToRow(Event e) =>
        new(e.StartedAt, e.CreatedAt, e.FinishedAt, e.Route?.TotalDistance ?? e.DistanceMeters);

    // Only a run that crossed the finish line (or was added with a time) has one
    private static int? FinishSeconds(RunRow r) =>
        r is { StartedAt: { } s, FinishedAt: { } f } ? (int)Math.Round((f - s).TotalSeconds) : null;
}

public record MoveRunRequest(Guid? SeriesId, string? NewSeriesName, EventType? NewSeriesType = null, double? NewSeriesCustomDistanceMeters = null);

public record SeriesRequest(string? Name, EventType? Type, double? CustomDistanceMeters);

// A new event asked for by name when starting, joining or moving a run
public record NewSeries(string? Name, EventType? Type, double? CustomDistanceMeters);

public record SplitFlagRequest(double StartMeters, double EndMeters);

public record SplitFlagDto(double StartMeters, double EndMeters);

public record AddRunRequest(
    DateTime Date,
    double DistanceMeters,
    SplitUnit? Unit,
    double[]? SplitSeconds,
    double? FinishSeconds);
