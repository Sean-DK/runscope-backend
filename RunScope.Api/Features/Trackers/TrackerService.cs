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
            // A command given up on can still turn out to have arrived
            var command = await db.TrackerCommands.FirstOrDefaultAsync(c =>
                c.TrackerId == tracker.Id && c.SerialNumber == serial &&
                (c.Status == TrackerCommandStatus.Sent || c.Status == TrackerCommandStatus.Failed), ct);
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

        // Crossing the finish (or a run ended elsewhere) ends race mode here
        await ReconcileAndSendAsync(db, tracker, connection, ct);
    }

    // Puts the tracker in race mode while a run is waiting on it, and back to
    // normal once none is. Called whenever a run starts or ends, and on every
    // message from the tracker, so a run ended any other way is caught too.
    public async Task SyncRaceModeAsync(Guid trackerId, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RunScopeDbContext>();
        var tracker = await db.Trackers.FirstOrDefaultAsync(t => t.Id == trackerId, ct);
        if (tracker is null) return;
        await ReconcileAndSendAsync(db, tracker, connections.Get(tracker.Imei), ct);
    }

    // One at a time per tracker, so two callers can't both queue the same mode change
    private async Task ReconcileAndSendAsync(RunScopeDbContext db, Tracker tracker, TrackerConnection? connection, CancellationToken ct)
    {
        var gate = _sendLocks.GetOrAdd(tracker.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await ReconcileRaceModeAsync(db, tracker, ct);
            if (connection is not null) await SendQueuedLockedAsync(db, tracker, connection, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ReconcileRaceModeAsync(RunScopeDbContext db, Tracker tracker, CancellationToken ct)
    {
        if (tracker.Status != TrackerLinkStatus.Linked) return;

        var racing = await db.Events.AnyAsync(e =>
            e.TrackerId == tracker.Id &&
            e.TrackingSource == TrackingSource.Tracker &&
            (e.Status == EventStatus.Pending || e.Status == EventStatus.Active), ct);
        var want = racing ? TrackerCommandKind.RaceMode : TrackerCommandKind.Normal;

        var modeCommands = await ModeCommandsAsync(db, tracker.Id, ct);
        // Never told anything: it's on whatever it was set up with, i.e. normal
        var have = modeCommands.LastOrDefault()?.Kind ?? TrackerCommandKind.Normal;
        if (have == want) return;

        // Stop pushing the other mode, then ask for this one
        foreach (var c in modeCommands.Where(c =>
                     c.Kind != want && c.Status is TrackerCommandStatus.Queued or TrackerCommandStatus.Sent))
            c.Status = TrackerCommandStatus.Cancelled;

        var o = options.Value;
        var (templates, interval) = racing
            ? (o.Commands.RaceModeOrDefault, o.RaceReportIntervalSeconds)
            : (o.Commands.NormalOrDefault, o.NormalReportIntervalSeconds);
        var now = DateTime.UtcNow;
        for (var i = 0; i < templates.Count; i++)
        {
            var template = templates[i];
            db.TrackerCommands.Add(new TrackerCommand
            {
                Id = Guid.NewGuid(),
                TrackerId = tracker.Id,
                Kind = want,
                Template = template.Replace("{interval}", interval.ToString()),
                SerialNumber = NewSerialNumber(),
                CreatedAt = now.AddTicks(i),   // sent in the order they're listed
            });
        }
        await db.SaveChangesAsync(ct);
        log.LogInformation("Tracker {Imei}: {Mode} queued", tracker.Imei, want);
    }

    private static Task<List<TrackerCommand>> ModeCommandsAsync(RunScopeDbContext db, Guid trackerId, CancellationToken ct) =>
        db.TrackerCommands
            .Where(c => c.TrackerId == trackerId &&
                        (c.Kind == TrackerCommandKind.RaceMode || c.Kind == TrackerCommandKind.Normal) &&
                        c.Status != TrackerCommandStatus.Cancelled)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync(ct);

    // Where race mode's at, for the app: Off, Starting, On, Stopping or
    // Failed (the tracker never acknowledged it)
    public static async Task<string> RaceModeAsync(RunScopeDbContext db, Guid trackerId, CancellationToken ct = default)
    {
        var commands = await ModeCommandsAsync(db, trackerId, ct);
        if (commands.Count == 0) return "Off";

        // The latest request is the run of same-kind commands at the end
        var kind = commands[^1].Kind;
        var batch = commands.AsEnumerable().Reverse().TakeWhile(c => c.Kind == kind).ToList();
        if (batch.Any(c => c.Status == TrackerCommandStatus.Failed)) return "Failed";
        var done = batch.All(c => c.Status == TrackerCommandStatus.Acked);
        return kind == TrackerCommandKind.RaceMode
            ? done ? "On" : "Starting"
            : done ? "Off" : "Stopping";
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
        // What's waiting, plus mode changes sent a while ago and still not
        // acknowledged: the tracker may have been asleep or out of signal
        var o = options.Value;
        var resendBefore = DateTime.UtcNow - TimeSpan.FromSeconds(o.CommandResendSeconds);
        var queued = await db.TrackerCommands
            .Where(c => c.TrackerId == tracker.Id &&
                        (c.Status == TrackerCommandStatus.Queued ||
                         (c.Status == TrackerCommandStatus.Sent && c.Kind != TrackerCommandKind.Verify && c.SentAt < resendBefore)))
            .OrderBy(c => c.CreatedAt)
            .ToListAsync(ct);
        if (queued.Count == 0) return;

        foreach (var command in queued.Where(c => c.Status == TrackerCommandStatus.Sent && c.Attempts >= o.MaxCommandAttempts))
        {
            command.Status = TrackerCommandStatus.Failed;
            log.LogWarning("Tracker {Imei} never acknowledged {Kind} {Serial}", tracker.Imei, command.Kind, command.SerialNumber);
        }
        queued.RemoveAll(c => c.Status == TrackerCommandStatus.Failed);
        if (queued.Count == 0)
        {
            await db.SaveChangesAsync(ct);
            return;
        }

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

        // Marked sent before they go out: the tracker can acknowledge faster than
        // this would otherwise get saved, and an acknowledgement is only matched
        // to a command that's been sent
        var previous = queued.ToDictionary(c => c.Id, c => (c.Status, c.SentAt));
        var now = DateTime.UtcNow;
        foreach (var command in queued)
        {
            command.Status = TrackerCommandStatus.Sent;
            command.SentAt = now;
            command.Attempts++;
        }
        await db.SaveChangesAsync(ct);

        var written = 0;
        try
        {
            foreach (var command in queued)
            {
                await connection.SendAsync(AtTrack.RenderCommand(command.Template, password, command.SerialNumber), ct);
                written++;
                log.LogInformation("Sent {Kind} to tracker {Imei} (attempt {Attempt})", command.Kind, tracker.Imei, command.Attempts);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The connection went: what didn't go out waits for the next one
            foreach (var command in queued.Skip(written))
            {
                (command.Status, command.SentAt) = previous[command.Id];
                command.Attempts--;
            }
            await db.SaveChangesAsync(CancellationToken.None);
            log.LogInformation("Tracker {Imei} went before its commands did", tracker.Imei);
        }
    }
}
