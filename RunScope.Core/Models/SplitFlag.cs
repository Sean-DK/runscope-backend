namespace RunScope.Core.Models;

// A stretch of a run the runner marked as bad data (usually GPS drift), so
// the splits through it don't count toward gold splits. Stored as distance
// rather than a split number so it covers the same ground in miles and km,
// and survives the run's splits being worked out again.
public class SplitFlag
{
    public Guid Id { get; set; }

    public Guid EventId { get; set; }

    public double StartMeters { get; set; }

    public double EndMeters { get; set; }

    public DateTime CreatedAt { get; set; }

    public Event Event { get; set; } = null!;
}
