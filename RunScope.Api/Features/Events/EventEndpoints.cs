using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RunScope.Api.Features.Series;
using RunScope.Api.Features.Trackers;
using RunScope.Api.Hubs;
using RunScope.Core.Data;
using RunScope.Core.Models;
using System.Security.Claims;

namespace RunScope.Api.Features.Events;

public static class EventEndpoints
{
    public static void MapEventEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/events");

        // POST /api/events
        group.MapPost("/", async (
            [FromBody] CreateEventRequest request,
            HttpContext ctx,
            RunScopeDbContext db,
            TrackerService trackers) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            if (await HasOngoingEvent(db, userId.Value))
                return Results.Conflict(OngoingEventMessage);

            var route = await db.Routes
                .Include(r => r.Waypoints)
                .Include(r => r.Segments)
                .FirstOrDefaultAsync(r => r.Id == request.RouteId && r.UserId == userId);

            if (route is null) return Results.NotFound("Route not found.");

            var (trackerId, trackerError) = await TrackerFor(db, userId.Value, request.TrackingSource);
            if (trackerError is not null) return Results.BadRequest(trackerError);

            // Every run belongs to an event; without one it's named after the route
            var (series, seriesError) = await SeriesEndpoints.ResolveSeriesAsync(db, userId.Value, request.SeriesId,
                new NewSeries(request.NewSeriesName, request.NewSeriesType, request.NewSeriesCustomDistanceMeters), route.Name);
            if (seriesError is not null) return Results.BadRequest(seriesError);
            if (series is null) return Results.NotFound("Event not found.");

            var ev = new Event
            {
                Id = Guid.NewGuid(),
                UserId = userId.Value,
                RouteId = route.Id,
                SeriesId = series.Id,
                Series = series,
                EventCode = await GenerateUniqueEventCode(db),
                Status = EventStatus.Pending,
                TargetTimeSeconds = request.TargetTimeSeconds,
                PrTimeSeconds = request.PrTimeSeconds,
                PaceStrategy = PaceFor(request.TargetTimeSeconds, request.PaceStrategy),
                TrackingSource = request.TrackingSource ?? TrackingSource.Phone,
                TrackerId = trackerId,
                CreatedAt = DateTime.UtcNow,
            };

            if (request.OpenToGroup == true)
            {
                var raceGroup = new RaceGroup { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow };
                db.RaceGroups.Add(raceGroup);
                ev.GroupId = raceGroup.Id;
            }

            db.Events.Add(ev);
            await db.SaveChangesAsync();

            // Wake the tracker up for the race
            if (trackerId is { } linked) await trackers.SyncRaceModeAsync(linked);

            return Results.Created($"/api/events/{ev.Id}", ToDto(ev, route));
        }).RequireAuthorization();

        // GET /api/events/active — returns the racer's current active event if one exists
        group.MapGet("/active", async (HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var ev = await db.Events
                .Include(e => e.Series)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Waypoints)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Segments)
                .Include(e => e.Locations.OrderByDescending(l => l.Timestamp).Take(1))
                .OrderByDescending(e => e.CreatedAt)
                .FirstOrDefaultAsync(e =>
                    e.UserId == userId &&
                    (e.Status == EventStatus.Pending ||
                     e.Status == EventStatus.Active ||
                     e.Status == EventStatus.Finished));

            return ev is null ? Results.NoContent() : Results.Ok(ToDto(ev, ev.Route!));
        }).RequireAuthorization();

        // GET /api/events/{id} — get event by ID (spectator join via link)
        group.MapGet("/{id:guid}", async (Guid id, RunScopeDbContext db) =>
        {
            var ev = await db.Events
                .Include(e => e.Series)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Waypoints)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Segments)
                .Include(e => e.Locations.OrderByDescending(l => l.Timestamp).Take(1))
                .FirstOrDefaultAsync(e => e.Id == id);

            if (ev is null) return Results.NotFound();

            return Results.Ok(ToDto(ev, ev.Route!));
        });

        // GET /api/events/{id}/locations — the full GPS track, oldest first.
        // Public like the event itself: spectators rebuild splits and replays from it.
        group.MapGet("/{id:guid}/locations", async (Guid id, RunScopeDbContext db) =>
        {
            if (!await db.Events.AnyAsync(e => e.Id == id)) return Results.NotFound();

            var locations = await db.EventLocations
                .AsNoTracking()
                .Where(l => l.EventId == id)
                .OrderBy(l => l.Timestamp)
                .ToListAsync();

            return Results.Ok(locations.Select(ToLocationDto));
        });

        // GET /api/events/{id}/records — the fastest full split in any of the
        // runner's earlier runs of the same type of event, per unit. A split
        // faster than this is gold. Public, like the run itself, so spectators
        // can see golds as they happen. Also carries the stretches of this run
        // marked as bad data, whose splits can't be gold either, and what
        // spectators need to be told what a gold split means: the runner's
        // first name and the type of event.
        group.MapGet("/{id:guid}/records", async (Guid id, RunScopeDbContext db) =>
        {
            var ev = await db.Events.FirstOrDefaultAsync(e => e.Id == id);
            if (ev is null) return Results.NotFound();

            var (mile, km) = await RunSplitStore.RecordsBeforeAsync(db, ev);
            var flags = await SeriesEndpoints.FlagsForAsync(db, ev.Id);
            var about = await db.Events
                .Where(e => e.Id == id)
                .Select(e => new { e.User.Name, e.Series.Type, e.Series.CustomDistanceMeters })
                .FirstAsync();
            return Results.Ok(new
            {
                mile,
                kilometer = km,
                flags,
                runnerFirstName = FirstName(about.Name),
                eventType = about.Type.ToString(),
                customDistanceMeters = about.CustomDistanceMeters,
            });
        });

        // GET /api/events/code/{code} — get event by code (spectator manual join)
        group.MapGet("/code/{code}", async (string code, RunScopeDbContext db) =>
        {
            var normalized = code.Trim().ToUpperInvariant();

            var ev = await db.Events
                .Include(e => e.Series)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Waypoints)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Segments)
                .Include(e => e.Locations.OrderByDescending(l => l.Timestamp).Take(1))
                .FirstOrDefaultAsync(e => e.EventCode == normalized);

            return ev is null ? Results.NotFound() : Results.Ok(ToDto(ev, ev.Route!));
        });

        // GET /api/events/past — racer's past events
        group.MapGet("/past", async (HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var events = await db.Events
                .Where(e =>
                    e.UserId == userId && !e.IsManual &&
                    (e.Status == EventStatus.Finished || e.Status == EventStatus.Ended))
                .Include(e => e.Series)
                .Include(e => e.Route)
                .Include(e => e.Locations.OrderByDescending(l => l.Timestamp).Take(1))
                .OrderByDescending(e => e.CreatedAt)
                .ToListAsync();

            return Results.Ok(events.Select(e => ToDto(e, e.Route!)));
        }).RequireAuthorization();

        // GET /api/events/past/{id} — past event detail
        group.MapGet("/past/{id:guid}", async (Guid id, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var ev = await db.Events
                .Include(e => e.Series)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Waypoints)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Segments)
                .Include(e => e.Locations.OrderByDescending(l => l.Timestamp).Take(1))
                .FirstOrDefaultAsync(e =>
                    e.Id == id &&
                    e.UserId == userId && !e.IsManual &&
                    (e.Status == EventStatus.Finished || e.Status == EventStatus.Ended || e.Status == EventStatus.Cancelled));

            return ev is null ? Results.NotFound() : Results.Ok(ToDto(ev, ev.Route!));
        }).RequireAuthorization();

        // POST /api/events/{id}/group — open a running event up so other runners can join it
        group.MapPost("/{id:guid}/group", async (
            Guid id,
            HttpContext ctx,
            RunScopeDbContext db,
            IHubContext<SpectatorHub> hub) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var ev = await db.Events
                .FirstOrDefaultAsync(e =>
                    e.Id == id &&
                    e.UserId == userId &&
                    (e.Status == EventStatus.Pending || e.Status == EventStatus.Active));

            if (ev is null) return Results.NotFound();

            if (ev.GroupId is null)
            {
                var raceGroup = new RaceGroup { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow };
                db.RaceGroups.Add(raceGroup);
                ev.GroupId = raceGroup.Id;
                await db.SaveChangesAsync();

                // Spectators already watching this runner switch over to the group view
                await hub.Clients
                    .Group(SpectatorGroups.ForEvent(ev.Id))
                    .SendAsync("GroupOpened", new { eventId = ev.Id, groupId = ev.GroupId });
            }

            return Results.Ok(new { groupId = ev.GroupId });
        }).RequireAuthorization();

        // PATCH /api/events/{id}/status
        group.MapPatch("/{id:guid}/status", async (
            Guid id,
            [FromBody] UpdateStatusRequest request,
            HttpContext ctx,
            RunScopeDbContext db,
            IHubContext<SpectatorHub> hub,
            TrackerService trackers) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var ev = await db.Events
                .FirstOrDefaultAsync(e => e.Id == id && e.UserId == userId);

            if (ev is null) return Results.NotFound();

            ev.Status = request.Status;
            if (request.StartedAt.HasValue) ev.StartedAt = request.StartedAt;
            if (request.FinishedAt.HasValue) ev.FinishedAt = request.FinishedAt;
            if (request.EndedAt.HasValue) ev.EndedAt = request.EndedAt;
            if (request.CancelReason.HasValue) ev.CancelReason = request.CancelReason;

            await CommitStatusAsync(db, hub, ev);

            // A finished or ended run lets its tracker rest again
            if (ev.TrackerId is { } trackerId) await trackers.SyncRaceModeAsync(trackerId);

            return Results.Ok(new { status = ev.Status.ToString() });
        }).RequireAuthorization();

        // POST /api/events/{id}/locations — push location update (racer only)
        group.MapPost("/{id:guid}/locations", async (
            Guid id,
            [FromBody] PushLocationRequest request,
            HttpContext ctx,
            RunScopeDbContext db,
            IHubContext<SpectatorHub> hub) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            if (request.Coordinates is not { Length: 2 })
                return Results.BadRequest("Coordinates must be [lng, lat].");

            var ev = await db.Events
                .FirstOrDefaultAsync(e =>
                    e.Id == id &&
                    e.UserId == userId &&
                    (e.Status == EventStatus.Pending || e.Status == EventStatus.Active));

            if (ev is null) return Results.NotFound();

            // The tracker's positions are the run's; the phone's would fight them
            if (ev.TrackingSource == TrackingSource.Tracker) return Results.Ok();

            var mostRecentLocation = await db.EventLocations
                .Where(l => l.EventId == id)
                .OrderByDescending(l => l.Timestamp)
                .FirstOrDefaultAsync();

            if (mostRecentLocation is not null && request.Timestamp <= mostRecentLocation.Timestamp)
            {
                return Results.Ok();
            }

            var location = new EventLocation
            {
                Id = Guid.NewGuid(),
                EventId = id,
                Longitude = request.Coordinates[0],
                Latitude = request.Coordinates[1],
                DistanceFromStart = request.DistanceFromStart,
                CurrentPaceSecondsPerMile = request.CurrentPaceSecondsPerMile,
                AveragePaceSecondsPerMile = request.AveragePaceSecondsPerMile,
                Timestamp = request.Timestamp,
            };

            db.EventLocations.Add(location);
            await db.SaveChangesAsync();

            // Broadcast to spectators via SignalR
            await hub.Clients
                .Groups(SpectatorGroups.For(ev))
                .SendAsync("LocationUpdate", LocationUpdateMessage(ev, location));

            return Results.Ok();
        }).RequireAuthorization();
    }

    // ── Shared helpers (also used by GroupEndpoints) ─────────────────────────

    internal const string OngoingEventMessage =
        "You already have a run in progress. End it before starting another.";

    // Saves a run's new status and lets everyone know - whether the runner's
    // phone said so or the server worked it out from their tracker
    internal static async Task CommitStatusAsync(RunScopeDbContext db, IHubContext<SpectatorHub> hub, Event ev)
    {
        await db.SaveChangesAsync();

        // The run's over: keep its splits for the event's records
        if (RunSplitStore.DoneStatuses.Contains(ev.Status))
            await RunSplitStore.SaveTrackedAsync(db, ev);

        // Broadcast status change to all spectators watching this event
        await hub.Clients
            .Groups(SpectatorGroups.For(ev))
            .SendAsync("StatusUpdate", StatusUpdateMessage(ev));
    }

    internal static object StatusUpdateMessage(Event ev) => new
    {
        eventId = ev.Id,
        status = ev.Status.ToString(),
        cancelReason = ev.CancelReason?.ToString(),
        startedAt = FormatUtc(ev.StartedAt),
        finishedAt = FormatUtc(ev.FinishedAt),
        endedAt = FormatUtc(ev.EndedAt),
    };

    internal static object LocationUpdateMessage(Event ev, EventLocation location) => new
    {
        eventId = ev.Id,
        coordinates = new[] { location.Longitude, location.Latitude },
        timestamp = FormatUtc(location.Timestamp),
        distanceFromStart = location.DistanceFromStart,
        currentPaceSecondsPerMile = location.CurrentPaceSecondsPerMile,
        averagePaceSecondsPerMile = location.AveragePaceSecondsPerMile,
    };

    internal static Guid? GetUserId(HttpContext ctx)
    {
        var claim = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier);
        return claim is null ? null : Guid.TryParse(claim, out var id) ? id : null;
    }

    // A runner can only host one event at a time — /active assumes as much
    internal static Task<bool> HasOngoingEvent(RunScopeDbContext db, Guid userId) =>
        db.Events.AnyAsync(e =>
            e.UserId == userId &&
            (e.Status == EventStatus.Pending ||
             e.Status == EventStatus.Active ||
             e.Status == EventStatus.Finished));

    // A tracker run needs a tracker that's linked and confirmed
    internal static async Task<(Guid? TrackerId, string? Error)> TrackerFor(
        RunScopeDbContext db, Guid userId, TrackingSource? source)
    {
        if (source != TrackingSource.Tracker) return (null, null);
        var tracker = await db.Trackers.FirstOrDefaultAsync(t => t.UserId == userId);
        return tracker is { Status: TrackerLinkStatus.Linked }
            ? (tracker.Id, null)
            : (null, "Link a tracker on the You page first.");
    }

    internal static async Task<string> GenerateUniqueEventCode(RunScopeDbContext db)
    {
        var eventCode = GenerateEventCode();
        // Deleted runs keep their codes, so they're checked too
        while (await db.Events.IgnoreQueryFilters().AnyAsync(e => e.EventCode == eventCode))
            eventCode = GenerateEventCode();
        return eventCode;
    }

    private static string GenerateEventCode()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        return new string(Enumerable.Range(0, 6)
            .Select(_ => chars[Random.Shared.Next(chars.Length)])
            .ToArray());
    }

    // A strategy without a target has nothing to pace against; a target without one is run even
    internal static PaceStrategy? PaceFor(int? targetTimeSeconds, PaceStrategy? strategy) =>
        targetTimeSeconds is > 0 ? strategy ?? PaceStrategy.Even : null;

    internal static object ToDto(Event ev, Core.Models.Route route) => new
    {
        id = ev.Id,
        eventCode = ev.EventCode,
        routeId = ev.RouteId,
        groupId = ev.GroupId,
        seriesId = ev.SeriesId,
        seriesName = ev.Series?.Name,
        targetTimeSeconds = ev.TargetTimeSeconds,
        prTimeSeconds = ev.PrTimeSeconds,
        paceStrategy = ev.PaceStrategy?.ToString(),
        trackingSource = ev.TrackingSource.ToString(),
        route = ToRouteDto(route),
        status = ev.Status.ToString(),
        cancelReason = ev.CancelReason?.ToString(),
        createdAt = FormatUtc(ev.CreatedAt),
        startedAt = FormatUtc(ev.StartedAt),
        finishedAt = FormatUtc(ev.FinishedAt),
        endedAt = FormatUtc(ev.EndedAt),
        lastLocation = ToLocationDto(ev.Locations.FirstOrDefault()),
    };

    internal static object ToRouteDto(Core.Models.Route route) => new
    {
        id = route.Id,
        name = route.Name,
        totalDistance = route.TotalDistance,
        createdAt = FormatUtc(route.CreatedAt),
        updatedAt = FormatUtc(route.UpdatedAt),
        waypoints = route.Waypoints
            .OrderBy(w => w.Order)
            .Select(w => new
            {
                id = w.Id,
                order = w.Order,
                coordinates = new[] { w.Longitude, w.Latitude },
            }),
        segments = route.Segments.Select(s => new
        {
            fromWaypointId = s.FromWaypointId,
            toWaypointId = s.ToWaypointId,
            distance = s.Distance,
            path = System.Text.Json.JsonSerializer.Deserialize<double[][]>(s.PathJson),
        }),
    };

    internal static object? ToLocationDto(EventLocation? loc) => loc is null ? null : new
    {
        coordinates = new[] { loc.Longitude, loc.Latitude },
        timestamp = FormatUtc(loc.Timestamp),
        distanceFromStart = loc.DistanceFromStart,
        currentPaceSecondsPerMile = loc.CurrentPaceSecondsPerMile,
        averagePaceSecondsPerMile = loc.AveragePaceSecondsPerMile,
    };

    internal static string? FormatUtc(DateTime? dt) =>
        dt.HasValue
            ? DateTime.SpecifyKind(dt.Value, DateTimeKind.Utc).ToString("O")
            : null;

    internal static string FormatUtc(DateTime dt) =>
        DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("O");

    private static string? FirstName(string name) =>
        name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
}

public record CreateEventRequest(
    Guid RouteId,
    int? TargetTimeSeconds,
    int? PrTimeSeconds,
    bool? OpenToGroup,
    PaceStrategy? PaceStrategy = null,
    Guid? SeriesId = null,          // an existing event of theirs...
    string? NewSeriesName = null,   // ...or a new one, of this type
    EventType? NewSeriesType = null,
    double? NewSeriesCustomDistanceMeters = null,
    TrackingSource? TrackingSource = null);
public record UpdateStatusRequest(
    EventStatus Status,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    DateTime? EndedAt,
    CancelReason? CancelReason);
public record PushLocationRequest(
    double[] Coordinates,
    double DistanceFromStart,
    double? CurrentPaceSecondsPerMile,
    double? AveragePaceSecondsPerMile,
    DateTime Timestamp);
