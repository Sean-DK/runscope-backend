namespace RunScope.Api.Features.Trackers;

// "Trackers" in configuration
public class TrackerOptions
{
    public const string Section = "Trackers";

    // Whether to listen for trackers at all
    public bool Enabled { get; set; } = true;

    // The TCP port trackers are configured to report to
    public int Port { get; set; } = 5004;

    // How long a tracker has to accept the test command, once it's been sent,
    // before linking is given up on (usually a wrong password)
    public int VerifyTimeoutMinutes { get; set; } = 10;

    // A connection that's said nothing for this long is closed
    public int IdleTimeoutMinutes { get; set; } = 30;

    // Acknowledge reports with +SACK, so a tracker set up to wait for one can
    // drop them from its buffer
    public bool AcknowledgeReports { get; set; } = true;

    // How often a tracker in race mode reports, and how often it goes back
    // to once the run's over
    public int RaceReportIntervalSeconds { get; set; } = 5;
    public int NormalReportIntervalSeconds { get; set; } = 300;

    // A race mode command that hasn't been acknowledged this long after it
    // went out is sent again, the next time the tracker says anything, up to
    // MaxCommandAttempts times in all
    public int CommandResendSeconds { get; set; } = 60;
    public int MaxCommandAttempts { get; set; } = 5;

    // A tracker run starts when the runner takes off from near the start line
    // faster than this, and finishes when they've covered the course and
    // dropped below it. Front runners wait right on the line, so it can't
    // start on reaching the line the way a phone run does.
    public double MovingSpeedMph { get; set; } = 6;

    // How near the start line "taking off" has to begin
    public double StartZoneMeters { get; set; } = 100;

    // How far along the course they have to keep going, above that speed,
    // before it counts: a stride or two before the gun shouldn't start the run
    public double StartConfirmMeters { get; set; } = 150;

    public TrackerCommandTemplates Commands { get; set; } = new();
}

// Commands are templates with {password} and {serial} placeholders. They
// follow the published protocol for Queclink's GL300 family and need checking
// against the GL30MG's own @Track protocol document before going live; they
// can be changed in configuration without a rebuild.
public class TrackerCommandTemplates
{
    // Asks for the current position: does nothing lasting, and the tracker
    // ignores it if the password is wrong, which is what makes it a test
    public string Verify { get; set; } = "AT+GTRTO={password},1,,,,,,{serial}$";

    // Sent when a tracker run is set up, and while one is waiting on the
    // tracker. {interval} is RaceReportIntervalSeconds. Unset uses the defaults
    // below (configured lists replace them rather than adding to them).
    public string[]? RaceMode { get; set; }

    // Sent once no run is waiting on it any more. {interval} is NormalReportIntervalSeconds.
    public string[]? Normal { get; set; }

    // GTFRI: fixed time reports (mode 1) every {interval} seconds.
    // GTNMD: non-movement detection, which lets the tracker sleep when still;
    // off for a race, so standing on the start line doesn't put it to sleep.
    public static readonly string[] DefaultRaceMode =
    [
        "AT+GTFRI={password},1,1,,0,0000,0000,,{interval},1000,1000,,0,0,,,,,{serial}$",
        "AT+GTNMD={password},0,,,,,,,,{serial}$",
    ];

    public static readonly string[] DefaultNormal =
    [
        "AT+GTFRI={password},1,1,,0,0000,0000,,{interval},1000,1000,,0,0,,,,,{serial}$",
        "AT+GTNMD={password},E,2,3,2,300,300,,,{serial}$",
    ];

    public IReadOnlyList<string> RaceModeOrDefault => RaceMode is { Length: > 0 } r ? r : DefaultRaceMode;
    public IReadOnlyList<string> NormalOrDefault => Normal is { Length: > 0 } n ? n : DefaultNormal;
}
