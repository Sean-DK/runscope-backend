using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RunScope.Api.Features.Routes;
using RunScope.Api.Features.Series;
using RunScope.Api.Features.Trackers;
using RunScope.Api.Hubs;
using RunScope.Core.Data;
using RunScope.Core.Models;
using static RunScope.Api.Features.Events.EventEndpoints;

namespace RunScope.Api.Features.Groups;

public static class GroupEndpoints
{
    public static void MapGroupEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/groups");

        // GET /api/groups/{id} — everything a spectator needs to watch a group race
        group.MapGet("/{id:guid}", async (Guid id, RunScopeDbContext db) =>
        {
            var events = await db.Events
                .Where(e => e.GroupId == id)
                .Include(e => e.User)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Waypoints)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Segments)
                .Include(e => e.Locations.OrderByDescending(l => l.Timestamp).Take(1))
                .OrderBy(e => e.CreatedAt)
                .AsSplitQuery()
                .ToListAsync();

            if (events.Count == 0) return Results.NotFound();

            // The runner who opened the group is the host. Runners can race the
            // host's course or their own (e.g. a 10K alongside a half marathon),
            // so each runner carries their own route.
            var host = events[0];

            return Results.Ok(new
            {
                id,
                hostEventId = host.Id,
                route = ToRouteDto(host.Route!),
                runners = events.Select(e => ToRunnerDto(e, e.Id == host.Id)),
            });
        });

        // POST /api/groups/join — join another runner's group race using their event code
        group.MapPost("/join", async (
            [FromBody] JoinGroupRequest request,
            HttpContext ctx,
            RunScopeDbContext db,
            IHubContext<SpectatorHub> hub,
            TrackerService trackers) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var code = request.EventCode?.Trim().ToUpperInvariant() ?? string.Empty;

            var target = await db.Events
                .Include(e => e.Series)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Waypoints)
                .Include(e => e.Route!)
                    .ThenInclude(r => r.Segments)
                .FirstOrDefaultAsync(e => e.EventCode == code);

            if (target is null)
                return Results.NotFound("Run not found. Check the code and try again.");

            if (target.GroupId is not { } groupId)
                return Results.Conflict("This runner hasn't opened their run to other runners.");

            if (await db.Events.AnyAsync(e => e.GroupId == groupId && e.UserId == userId))
                return Results.Conflict("You're already part of this group race.");

            // Only joinable while someone in the group is still out on the course
            var isOpen = await db.Events.AnyAsync(e =>
                e.GroupId == groupId &&
                (e.Status == EventStatus.Pending || e.Status == EventStatus.Active));
            if (!isOpen)
                return Results.Conflict("This group race has already wrapped up.");

            if (await HasOngoingEvent(db, userId.Value))
                return Results.Conflict(OngoingEventMessage);

            var (trackerId, trackerError) = await TrackerFor(db, userId.Value, request.TrackingSource);
            if (trackerError is not null) return Results.BadRequest(trackerError);

            RunScope.Core.Models.Route route;
            if (request.RouteId is { } ownRouteId)
            {
                // Racing a different distance on the day - one of their own routes
                var own = await db.Routes
                    .Include(r => r.Waypoints)
                    .Include(r => r.Segments)
                    .FirstOrDefaultAsync(r => r.Id == ownRouteId && r.UserId == userId);
                if (own is null) return Results.NotFound("Route not found.");
                route = own;
            }
            else
            {
                // Each runner gets their own copy of the course so their event
                // (and past event history) doesn't depend on someone else's route
                route = RouteEndpoints.CopyRoute(target.Route!, userId.Value);
                db.Routes.Add(route);
            }

            // The joiner files this run under one of their own events - by
            // default one named like the host's (e.g. their own "Akron Marathon")
            var (series, seriesError) = await SeriesEndpoints.ResolveSeriesAsync(
                db, userId.Value, request.SeriesId,
                new NewSeries(request.NewSeriesName, request.NewSeriesType, request.NewSeriesCustomDistanceMeters),
                target.Series?.Name ?? route.Name);
            if (seriesError is not null) return Results.BadRequest(seriesError);
            if (series is null) return Results.NotFound("Event not found.");

            var ev = new Event
            {
                Id = Guid.NewGuid(),
                UserId = userId.Value,
                RouteId = route.Id,
                SeriesId = series.Id,
                Series = series,
                GroupId = groupId,
                EventCode = await GenerateUniqueEventCode(db),
                Status = EventStatus.Pending,
                TargetTimeSeconds = request.TargetTimeSeconds,
                PrTimeSeconds = request.PrTimeSeconds,
                PaceStrategy = PaceFor(request.TargetTimeSeconds, request.PaceStrategy),
                TrackingSource = request.TrackingSource ?? TrackingSource.Phone,
                TrackerId = trackerId,
                CreatedAt = DateTime.UtcNow,
            };

            db.Events.Add(ev);
            await db.SaveChangesAsync();

            if (trackerId is { } linked) await trackers.SyncRaceModeAsync(linked);

            await hub.Clients
                .Group(SpectatorGroups.ForRaceGroup(groupId))
                .SendAsync("RunnerJoined", new { eventId = ev.Id });

            return Results.Created($"/api/events/{ev.Id}", ToDto(ev, route));
        }).RequireAuthorization();
    }

    private static object ToRunnerDto(Event ev, bool isHost) => new
    {
        eventId = ev.Id,
        runnerName = ShortName(ev.User.Name),
        isHost,
        status = ev.Status.ToString(),
        cancelReason = ev.CancelReason?.ToString(),
        createdAt = FormatUtc(ev.CreatedAt),
        startedAt = FormatUtc(ev.StartedAt),
        finishedAt = FormatUtc(ev.FinishedAt),
        endedAt = FormatUtc(ev.EndedAt),
        targetTimeSeconds = ev.TargetTimeSeconds,
        prTimeSeconds = ev.PrTimeSeconds,
        paceStrategy = ev.PaceStrategy?.ToString(),
        lastLocation = ToLocationDto(ev.Locations.FirstOrDefault()),
        route = ToRouteDto(ev.Route!),
    };

    // Group race pages are public to anyone with a code, so only share
    // a first name and last initial - e.g. "Jordan Smith" -> "Jordan S."
    private static string ShortName(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => "Runner",
            1 => parts[0],
            _ => $"{parts[0]} {char.ToUpperInvariant(parts[^1][0])}.",
        };
    }
}

// RouteId: race one of your own routes instead of the host's course
public record JoinGroupRequest(
    string EventCode,
    int? TargetTimeSeconds,
    int? PrTimeSeconds,
    Guid? RouteId,
    PaceStrategy? PaceStrategy = null,
    Guid? SeriesId = null,
    string? NewSeriesName = null,
    EventType? NewSeriesType = null,
    double? NewSeriesCustomDistanceMeters = null,
    TrackingSource? TrackingSource = null);
