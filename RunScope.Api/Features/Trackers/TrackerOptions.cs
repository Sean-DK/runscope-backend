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
}
