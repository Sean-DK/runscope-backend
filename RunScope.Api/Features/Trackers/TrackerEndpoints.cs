using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RunScope.Api.Features.Events;
using RunScope.Core.Data;
using RunScope.Core.Models;

namespace RunScope.Api.Features.Trackers;

public static class TrackerEndpoints
{
    // Someone else's link attempt that never went anywhere stops holding the
    // IMEI after this long
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(30);

    public static void MapTrackerEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/trackers").RequireAuthorization();

        // GET /api/trackers/mine — the runner's tracker, if they've linked one
        group.MapGet("/mine", async (HttpContext ctx, RunScopeDbContext db, TrackerService trackers, TrackerConnections connections) =>
        {
            var userId = EventEndpoints.GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var tracker = await db.Trackers.FirstOrDefaultAsync(t => t.UserId == userId);
            if (tracker is null) return Results.Ok(new { tracker = (object?)null });

            var verify = await LatestVerifyAsync(db, tracker.Id);
            if (trackers.VerifyTimedOut(tracker, verify))
            {
                tracker.Status = TrackerLinkStatus.Failed;
                verify!.Status = TrackerCommandStatus.Cancelled;
                await db.SaveChangesAsync();
            }
            var raceMode = await TrackerService.RaceModeAsync(db, tracker.Id);
            return Results.Ok(new { tracker = ToDto(tracker, verify, connections, raceMode) });
        });

        // POST /api/trackers — link a tracker by its IMEI and command password.
        // It's linked once it accepts a test command with that password.
        group.MapPost("/", async (
            [FromBody] LinkTrackerRequest request,
            HttpContext ctx,
            RunScopeDbContext db,
            TrackerService trackers,
            TrackerConnections connections,
            IOptions<TrackerOptions> options) =>
        {
            var userId = EventEndpoints.GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var imei = request.Imei?.Trim().Replace(" ", "") ?? "";
            if (!AtTrack.IsImei(imei))
                return Results.BadRequest("That doesn't look like an IMEI. It's the 15-digit number on the tracker's label.");
            if (PasswordError(request.Password) is { } passwordError)
                return Results.BadRequest(passwordError);

            var mine = await db.Trackers.FirstOrDefaultAsync(t => t.UserId == userId);
            if (mine is { Status: TrackerLinkStatus.Linked })
                return Results.Conflict("Unlink your current tracker first.");

            var claimed = await db.Trackers.FirstOrDefaultAsync(t => t.Imei == imei && t.UserId != userId);
            if (claimed is not null)
            {
                if (claimed.Status == TrackerLinkStatus.Linked)
                    return Results.Conflict("That tracker is linked to another account.");
                if (DateTime.UtcNow - claimed.CreatedAt < StaleClaim)
                    return Results.Conflict("Someone is in the middle of linking that tracker. Try again in a little while.");
                db.Trackers.Remove(claimed);
            }
            // An earlier attempt of their own that didn't work out is replaced
            if (mine is not null) db.Trackers.Remove(mine);
            await db.SaveChangesAsync();

            var tracker = new Tracker
            {
                Id = Guid.NewGuid(),
                UserId = userId.Value,
                Imei = imei,
                PasswordProtected = trackers.ProtectPassword(request.Password!),
                Status = TrackerLinkStatus.Pending,
                CreatedAt = DateTime.UtcNow,
            };
            db.Trackers.Add(tracker);
            var verify = QueueVerify(db, tracker.Id, options.Value);
            await db.SaveChangesAsync();

            await trackers.FlushAsync(imei, ctx.RequestAborted);
            await db.Entry(verify).ReloadAsync();
            await db.Entry(tracker).ReloadAsync();
            return Results.Ok(ToDto(tracker, verify, connections));
        });

        // POST /api/trackers/mine/retry — try linking again, usually with a corrected password
        group.MapPost("/mine/retry", async (
            [FromBody] RetryTrackerRequest request,
            HttpContext ctx,
            RunScopeDbContext db,
            TrackerService trackers,
            TrackerConnections connections,
            IOptions<TrackerOptions> options) =>
        {
            var userId = EventEndpoints.GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var tracker = await db.Trackers.FirstOrDefaultAsync(t => t.UserId == userId);
            if (tracker is null) return Results.NotFound();
            if (tracker.Status == TrackerLinkStatus.Linked) return Results.Conflict("This tracker is already linked.");
            if (request.Password is not null)
            {
                if (PasswordError(request.Password) is { } passwordError) return Results.BadRequest(passwordError);
                tracker.PasswordProtected = trackers.ProtectPassword(request.Password);
            }

            await db.TrackerCommands
                .Where(c => c.TrackerId == tracker.Id && c.Kind == TrackerCommandKind.Verify &&
                            (c.Status == TrackerCommandStatus.Queued || c.Status == TrackerCommandStatus.Sent))
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, TrackerCommandStatus.Cancelled));
            tracker.Status = TrackerLinkStatus.Pending;
            var verify = QueueVerify(db, tracker.Id, options.Value);
            await db.SaveChangesAsync();

            await trackers.FlushAsync(tracker.Imei, ctx.RequestAborted);
            await db.Entry(verify).ReloadAsync();
            await db.Entry(tracker).ReloadAsync();
            return Results.Ok(ToDto(tracker, verify, connections));
        });

        // DELETE /api/trackers/mine — unlink it
        group.MapDelete("/mine", async (HttpContext ctx, RunScopeDbContext db) =>
        {
            var userId = EventEndpoints.GetUserId(ctx);
            if (userId is null) return Results.Unauthorized();

            var tracker = await db.Trackers.FirstOrDefaultAsync(t => t.UserId == userId);
            if (tracker is null) return Results.NotFound();

            // Its run would go quiet partway through
            var inUse = await db.Events.AnyAsync(e =>
                e.TrackerId == tracker.Id &&
                (e.Status == EventStatus.Pending || e.Status == EventStatus.Active));
            if (inUse) return Results.Conflict("Your tracker is tracking a run. End the run first.");

            db.Trackers.Remove(tracker);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }

    private static TrackerCommand QueueVerify(RunScopeDbContext db, Guid trackerId, TrackerOptions options)
    {
        var command = new TrackerCommand
        {
            Id = Guid.NewGuid(),
            TrackerId = trackerId,
            Kind = TrackerCommandKind.Verify,
            Template = options.Commands.Verify,
            SerialNumber = TrackerService.NewSerialNumber(),
            CreatedAt = DateTime.UtcNow,
        };
        db.TrackerCommands.Add(command);
        return command;
    }

    private static Task<TrackerCommand?> LatestVerifyAsync(RunScopeDbContext db, Guid trackerId) =>
        db.TrackerCommands
            .Where(c => c.TrackerId == trackerId && c.Kind == TrackerCommandKind.Verify)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync();

    // Commas and $ would break the command it's put into
    private static string? PasswordError(string? password) =>
        string.IsNullOrEmpty(password) ? "Enter the tracker's password."
        : password.Length > 20 ? "That password is too long for a tracker."
        : password.Any(c => c is ',' or '$' || char.IsControl(c) || char.IsWhiteSpace(c))
            ? "Tracker passwords can't contain spaces, commas or $."
        : null;

    private static object ToDto(Tracker t, TrackerCommand? verify, TrackerConnections connections, string raceMode = "Off") => new
    {
        id = t.Id,
        imei = t.Imei,
        status = t.Status.ToString(),
        // Still waiting for the tracker to check in so it can be sent the test
        waitingForTracker = t.Status == TrackerLinkStatus.Pending && verify?.Status == TrackerCommandStatus.Queued,
        connected = connections.IsConnected(t.Imei),
        lastSeenAt = EventEndpoints.FormatUtc(t.LastSeenAt),
        lastFixAt = EventEndpoints.FormatUtc(t.LastFixAt),
        lastPosition = t.LastLongitude is { } lng && t.LastLatitude is { } lat ? new[] { lng, lat } : null,
        batteryPercent = t.BatteryPercent,
        linkedAt = EventEndpoints.FormatUtc(t.LinkedAt),
        // Off, Starting, On, Stopping or Failed
        raceMode,
    };
}

public record LinkTrackerRequest(string? Imei, string? Password);
public record RetryTrackerRequest(string? Password);
