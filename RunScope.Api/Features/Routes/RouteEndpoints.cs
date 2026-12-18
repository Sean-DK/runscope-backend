using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RunScope.Core.Data;
using RunScope.Core.Models;
using System.Security.Claims;
using System.Text.Json;

namespace RunScope.Api.Features.Routes;

public static class RouteEndpoints
{
    public static void MapRouteEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/routes").RequireAuthorization();

        // GET /api/routes — the runner's routes for lists and pickers: name,
        // distance and waypoints (enough for a thumbnail). Each route's full
        // road geometry can be hundreds of KB, so it's only sent by /{id}.
        group.MapGet("/", async (HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var routes = await db.Routes
                .AsNoTracking()
                .Where(r => r.UserId == userId)
                .OrderByDescending(r => r.UpdatedAt)
                .Select(r => new
                {
                    r.Id,
                    r.Name,
                    r.TotalDistance,
                    r.CreatedAt,
                    r.UpdatedAt,
                    Waypoints = r.Waypoints
                        .OrderBy(w => w.Order)
                        .Select(w => new { w.Id, w.Order, w.Longitude, w.Latitude })
                        .ToList(),
                })
                .ToListAsync();

            return Results.Ok(routes.Select(r => new
            {
                id = r.Id,
                name = r.Name,
                totalDistance = r.TotalDistance,
                createdAt = FormatUtc(r.CreatedAt),
                updatedAt = FormatUtc(r.UpdatedAt),
                waypoints = r.Waypoints.Select(w => new
                {
                    id = w.Id,
                    order = w.Order,
                    coordinates = new[] { w.Longitude, w.Latitude },
                }),
            }));
        });

        // GET /api/routes/{id}
        group.MapGet("/{id:guid}", async (Guid id, HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var route = await db.Routes
                .AsNoTracking()
                .AsSplitQuery()
                .Include(r => r.Waypoints)
                .Include(r => r.Segments)
                .FirstOrDefaultAsync(r => r.Id == id && r.UserId == userId);

            return route is null ? Results.NotFound() : Results.Ok(ToDto(route));
        });

        // GET /api/routes/shared/{id} — public, no auth required
        app.MapGet("/api/routes/shared/{id:guid}", async (Guid id, RunScopeDbContext db) =>
        {
            var route = await db.Routes
                .AsNoTracking()
                .AsSplitQuery()
                .Include(r => r.Waypoints)
                .Include(r => r.Segments)
                .FirstOrDefaultAsync(r => r.Id == id);

            return route is null ? Results.NotFound() : Results.Ok(ToDto(route));
        });

        // POST /api/routes
        group.MapPost("/", async (
            [FromBody] UpsertRouteRequest request,
            HttpContext ctx,
            RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var route = new Core.Models.Route
            {
                Id = Guid.NewGuid(),
                UserId = userId.Value,
                Name = request.Name,
                TotalDistance = request.TotalDistance,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };

            var (waypoints, segments) = BuildWaypointsAndSegments(route.Id, request.Waypoints, request.Segments);

            route.Waypoints = waypoints;
            route.Segments = segments;

            db.Routes.Add(route);
            await db.SaveChangesAsync();

            return Results.Created($"/api/routes/{route.Id}", ToDto(route));
        });

        // PUT /api/routes/{id}
        group.MapPut("/{id:guid}", async (
            Guid id,
            [FromBody] UpsertRouteRequest request,
            HttpContext ctx,
            RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var route = await db.Routes
                .FirstOrDefaultAsync(r => r.Id == id && r.UserId == userId);

            if (route is null) return Results.NotFound();

            route.Name = request.Name;
            route.TotalDistance = request.TotalDistance;
            route.UpdatedAt = DateTime.UtcNow;

            var existingWaypoints = await db.RouteWaypoints
                .Where(w => w.RouteId == id)
                .ToListAsync();
            var existingSegments = await db.RouteSegments
                .Where(s => s.RouteId == id)
                .ToListAsync();

            db.RouteWaypoints.RemoveRange(existingWaypoints);
            db.RouteSegments.RemoveRange(existingSegments);
            await db.SaveChangesAsync();

            var (newWaypoints, newSegments) = BuildWaypointsAndSegments(route.Id, request.Waypoints, request.Segments);

            db.RouteWaypoints.AddRange(newWaypoints);
            db.RouteSegments.AddRange(newSegments);
            await db.SaveChangesAsync();

            route.Waypoints = newWaypoints;
            route.Segments = newSegments;

            return Results.Ok(ToDto(route));
        });

        group.MapDelete("/{id:guid}", async (
            Guid id,
            HttpContext ctx,
            RunScopeDbContext db,
            bool force = false) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var route = await db.Routes
                .FirstOrDefaultAsync(r => r.Id == id && r.UserId == userId);

            if (route is null) return Results.NotFound();

            var touchedSeries = new List<Guid>();
            if (!force)
            {
                var hasLinkedEvents = await db.Events.AnyAsync(e => e.RouteId == id);
                if (hasLinkedEvents)
                    return Results.Conflict(
                        "This route has past runs linked to it and cannot be deleted. " +
                        "You can still edit the route.");
            }
            else
            {
                // Force delete — remove linked events first
                var linkedEvents = await db.Events
                    .Where(e => e.RouteId == id)
                    .ToListAsync();
                db.Events.RemoveRange(linkedEvents);
                touchedSeries = linkedEvents.Select(e => e.SeriesId).Distinct().ToList();
            }

            // Deleted runs on this route let go of it, so they don't hold it up
            await db.Events.IgnoreQueryFilters()
                .Where(e => e.RouteId == id && e.DeletedAt != null)
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.RouteId, (Guid?)null));

            db.Routes.Remove(route);

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                return Results.Conflict(
                    "This route could not be deleted because it has linked runs.");
            }

            // Events whose only runs were on this route have nothing left in them
            if (touchedSeries.Count > 0)
                await db.EventSeries
                    .Where(s => touchedSeries.Contains(s.Id) && !s.Runs.Any())
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.DeletedAt, DateTime.UtcNow));

            return Results.NoContent();
        });

        // POST /api/routes/shared/{id}/save — save a shared route as a copy
        app.MapPost("/api/routes/shared/{id:guid}/save", async (
            Guid id,
            HttpContext ctx,
            RunScopeDbContext db) =>
        {
            var userId = GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var source = await db.Routes
                .AsNoTracking()
                .AsSplitQuery()
                .Include(r => r.Waypoints)
                .Include(r => r.Segments)
                .FirstOrDefaultAsync(r => r.Id == id);

            if (source is null) return Results.NotFound();

            var copy = CopyRoute(source, userId.Value);

            db.Routes.Add(copy);
            await db.SaveChangesAsync();

            return Results.Created($"/api/routes/{copy.Id}", ToDto(copy));
        }).RequireAuthorization();
    }

    // ── Shared helpers ──────────────────────────────────────────────────────

    // Deep-copies a route (waypoints + segments) into another user's account.
    // Segments reference waypoints by ID, so the copy's segments are remapped
    // onto the copy's new waypoint IDs - otherwise the route line can't be rebuilt.
    internal static Core.Models.Route CopyRoute(Core.Models.Route source, Guid userId)
    {
        var routeId = Guid.NewGuid();
        var idMap = source.Waypoints.ToDictionary(w => w.Id, _ => Guid.NewGuid());

        return new Core.Models.Route
        {
            Id = routeId,
            UserId = userId,
            Name = source.Name,
            TotalDistance = source.TotalDistance,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Waypoints = source.Waypoints.Select(w => new RouteWaypoint
            {
                Id = idMap[w.Id],
                RouteId = routeId,
                Order = w.Order,
                Longitude = w.Longitude,
                Latitude = w.Latitude,
            }).ToList(),
            Segments = source.Segments.Select(s => new RouteSegment
            {
                Id = Guid.NewGuid(),
                RouteId = routeId,
                FromWaypointId = idMap.TryGetValue(s.FromWaypointId, out var fromId) ? fromId : s.FromWaypointId,
                ToWaypointId = idMap.TryGetValue(s.ToWaypointId, out var toId) ? toId : s.ToWaypointId,
                Distance = s.Distance,
                PathJson = s.PathJson,
            }).ToList(),
        };
    }

    private static (List<RouteWaypoint> waypoints, List<RouteSegment> segments) BuildWaypointsAndSegments(
        Guid routeId,
        List<WaypointRequest> waypointRequests,
        List<SegmentRequest> segmentRequests)
    {
        var idMap = waypointRequests.ToDictionary(
            w => w.ClientId,
            w => Guid.NewGuid()
        );

        var waypoints = waypointRequests.Select(w => new RouteWaypoint
        {
            Id = idMap[w.ClientId],
            RouteId = routeId,
            Order = w.Order,
            Longitude = w.Coordinates[0],
            Latitude = w.Coordinates[1],
        }).ToList();

        var segments = segmentRequests.Select(s => new RouteSegment
        {
            Id = Guid.NewGuid(),
            RouteId = routeId,
            FromWaypointId = idMap.TryGetValue(s.FromWaypointId, out var fromId) ? fromId : s.FromWaypointId,
            ToWaypointId = idMap.TryGetValue(s.ToWaypointId, out var toId) ? toId : s.ToWaypointId,
            Distance = s.Distance,
            PathJson = JsonSerializer.Serialize(s.Path),
        }).ToList();

        return (waypoints, segments);
    }

    private static Guid? GetUserId(HttpContext ctx)
    {
        var claim = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier);
        return claim is null ? null : Guid.TryParse(claim, out var id) ? id : null;
    }

    private static object ToDto(Core.Models.Route r) => new
    {
        id = r.Id,
        name = r.Name,
        totalDistance = r.TotalDistance,
        createdAt = FormatUtc(r.CreatedAt),
        updatedAt = FormatUtc(r.UpdatedAt),
        waypoints = r.Waypoints
            .OrderBy(w => w.Order)
            .Select(w => new
            {
                id = w.Id,
                order = w.Order,
                coordinates = new[] { w.Longitude, w.Latitude },
            }),
        segments = r.Segments.Select(s => new
        {
            fromWaypointId = s.FromWaypointId,
            toWaypointId = s.ToWaypointId,
            distance = s.Distance,
            path = JsonSerializer.Deserialize<double[][]>(s.PathJson),
        }),
    };

    private static string FormatUtc(DateTime dt) =>
        DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("O");
}

public record WaypointRequest(Guid ClientId, int Order, double[] Coordinates);
public record SegmentRequest(Guid FromWaypointId, Guid ToWaypointId, double Distance, double[][] Path);
public record UpsertRouteRequest(string Name, double TotalDistance, List<WaypointRequest> Waypoints, List<SegmentRequest> Segments);