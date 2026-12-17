using System.Collections.Concurrent;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RunScope.Core.Data;
using RunScope.Core.Models;

namespace RunScope.Api.Features.Trackers;

// What happens when a tracker says something, and getting commands to it
public sealed class TrackerService(
    IServiceScopeFactory scopes,
    TrackerConnections connections,
    TrackerRuns runs,
    IDataProtectionProvider dataProtection,
    IOptions<TrackerOptions> options,
    ILogger<TrackerService> log)
{
    private readonly IDataProtector _passwords = dataProtection.CreateProtector("RunScope.Trackers.Password.v1");

    // A command is sent once: an incoming message and a newly queued command
    // can both try to send what's waiting at the same moment
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _sendLocks = new();

    public string ProtectPassword(string password) => _passwords.Protect(password);

    public async Task HandleAsync(TrackerConnection connection, AtTrackMessage message, CancellationToken ct)
    {
        connections.Register(message.Imei, connection);

        // Replies first: they're owed whether or not we know this tracker
        if (message.IsHeartbeat)
            await connection.SendAsync(AtTrack.HeartbeatReply(message), ct);
        else if (message.IsReport && options.Value.AcknowledgeReports)
            await connection.SendAsync(AtTrack.ReportReply(message), ct);

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RunScopeDbContext>();
        var tracker = await db.Trackers.FirstOrDefaultAsync(t => t.Imei == message.Imei, ct);
        if (tracker is null)
        {
            log.LogDebug("Message from unlinked tracker {Imei}: {Type}", message.Imei, message.Type);
            return;
        }

        var now = DateTime.UtcNow;
        tracker.LastSeenAt = now;
        tracker.ProtocolVersion = message.ProtocolVersion;

        var fixes = message.IsReport ? AtTrack.Fixes(message) : [];
        if (message.IsReport)
        {
            var latest = fixes.MaxBy(f => f.Time);
            if (latest is not null && (tracker.LastFixAt is null || latest.Time > tracker.LastFixAt))
            {
                tracker.LastFixAt = latest.Time;
                tracker.LastLatitude = latest.Latitude;
                tracker.LastLongitude = latest.Longitude;
            }
            if (AtTrack.BatteryPercent(message) is { } battery) tracker.BatteryPercent = battery;
        }

        if (message.AckSerialNumber is { } serial)
        {
            var command = await db.TrackerCommands.FirstOrDefaultAsync(c =>
                c.TrackerId == tracker.Id && c.SerialNumber == serial && c.Status == TrackerCommandStatus.Sent, ct);
            if (command is not null)
            {
                command.Status = TrackerCommandStatus.Acked;
                command.AckedAt = now;
                // Taking a command means the password was right: the runner controls it
                if (command.Kind == TrackerCommandKind.Verify && tracker.Status != TrackerLinkStatus.Linked)
                {
                    tracker.Status = TrackerLinkStatus.Linked;
                    tracker.LinkedAt = now;
                    log.LogInformation("Tracker {Imei} linked", tracker.Imei);
                }
            }
        }

        await db.SaveChangesAsync(ct);

        // A run waiting on this tracker gets its positions
        if (fixes.Count > 0 && tracker.Status == TrackerLinkStatus.Linked)
            await runs.IngestAsync(db, tracker, fixes, ct);

        await SendQueuedAsync(db, tracker, connection, ct);
    }

    // Sends whatever's waiting for this tracker, if it's connected
    public async Task FlushAsync(string imei, CancellationToken ct)
    {
        if (connections.Get(imei) is not { } connection) return;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RunScopeDbContext>();
        var tracker = await db.Trackers.FirstOrDefaultAsync(t => t.Imei == imei, ct);
        if (tracker is not null) await SendQueuedAsync(db, tracker, connection, ct);
    }

    public static string NewSerialNumber() =>
        // FFFF is what tools use by default; leave it to them
        Random.Shared.Next(0, 0xFFFF).ToString("X4");

    // A link whose test command went out long enough ago without being
    // accepted has failed, most likely on the password
    public bool VerifyTimedOut(Tracker tracker, TrackerCommand? verify) =>
        tracker.Status == TrackerLinkStatus.Pending &&
        verify is { Status: TrackerCommandStatus.Sent, SentAt: { } sent } &&
        DateTime.UtcNow - sent > TimeSpan.FromMinutes(options.Value.VerifyTimeoutMinutes);

    private async Task SendQueuedAsync(RunScopeDbContext db, Tracker tracker, TrackerConnection connection, CancellationToken ct)
    {
        var gate = _sendLocks.GetOrAdd(tracker.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await SendQueuedLockedAsync(db, tracker, connection, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task SendQueuedLockedAsync(RunScopeDbContext db, Tracker tracker, TrackerConnection connection, CancellationToken ct)
    {
        var queued = await db.TrackerCommands
            .Where(c => c.TrackerId == tracker.Id && c.Status == TrackerCommandStatus.Queued)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync(ct);
        if (queued.Count == 0) return;

        string password;
        try
        {
            password = _passwords.Unprotect(tracker.PasswordProtected);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Can't read the password for tracker {Imei}", tracker.Imei);
            return;
        }

        foreach (var command in queued)
        {
            await connection.SendAsync(AtTrack.RenderCommand(command.Template, password, command.SerialNumber), ct);
            command.Status = TrackerCommandStatus.Sent;
            command.SentAt = DateTime.UtcNow;
            log.LogInformation("Sent {Kind} to tracker {Imei}", command.Kind, tracker.Imei);
        }
        await db.SaveChangesAsync(ct);
    }
}
