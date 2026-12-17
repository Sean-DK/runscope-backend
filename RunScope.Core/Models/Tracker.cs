namespace RunScope.Core.Models;

public enum TrackerLinkStatus
{
    Pending,   // waiting for the tracker to accept a test command
    Linked,    // it did: the runner controls it
    Failed,    // it was sent the test command and never accepted it
}

public enum TrackerCommandKind
{
    Verify,    // harmless command that proves the password is right
    RaceMode,  // report every few seconds and don't sleep: a run is waiting on it
    Normal,    // back to reporting now and then, sleeping in between
}

public enum TrackerCommandStatus
{
    Queued,    // waiting for the tracker to connect
    Sent,
    Acked,
    Cancelled,
    Failed,    // sent again and again and never acknowledged
}

// A GPS tracker (e.g. a Queclink GL30MG) linked to a runner's account, so it
// can feed their runs instead of their phone. Trackers identify themselves by
// IMEI in every message they send.
public class Tracker
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    // 15 digits, unique: a tracker belongs to one account
    public string Imei { get; set; } = string.Empty;

    // The tracker's command password, encrypted. Commands are refused without
    // it, so the tracker accepting one is what proves the runner controls it.
    public string PasswordProtected { get; set; } = string.Empty;

    public TrackerLinkStatus Status { get; set; } = TrackerLinkStatus.Pending;

    // From its messages: identifies the model and firmware
    public string? ProtocolVersion { get; set; }

    public DateTime? LastSeenAt { get; set; }

    public DateTime? LastFixAt { get; set; }

    public double? LastLatitude { get; set; }

    public double? LastLongitude { get; set; }

    public int? BatteryPercent { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? LinkedAt { get; set; }

    public User User { get; set; } = null!;

    public ICollection<TrackerCommand> Commands { get; set; } = [];
}

// A command waiting for, or sent to, a tracker. Trackers only take commands
// while connected, and a sleeping one may only connect every few minutes, so
// they queue here until it does.
public class TrackerCommand
{
    public Guid Id { get; set; }

    public Guid TrackerId { get; set; }

    public TrackerCommandKind Kind { get; set; }

    public TrackerCommandStatus Status { get; set; } = TrackerCommandStatus.Queued;

    // The command with a {password} placeholder, filled in only as it's sent
    public string Template { get; set; } = string.Empty;

    // Four hex digits the tracker echoes back in its acknowledgement
    public string SerialNumber { get; set; } = string.Empty;

    // How many times it's been sent: race mode commands are sent again
    // until they're acknowledged, up to a limit
    public int Attempts { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? SentAt { get; set; }

    public DateTime? AckedAt { get; set; }

    public Tracker Tracker { get; set; } = null!;
}
