namespace RunScope.Core.Models;

public enum EventStatus
{
    Pending,
    Active,
    Finished,
    Cancelled,
    Ended
}

public enum CancelReason
{
    DNF,
    Injury,
    Weather,
    Other
}

// How the runner plans to spread their target time over the course
public enum PaceStrategy
{
    Even,
    Positive,   // faster first half, slower second
    Negative    // slower first half, faster second
}

// Where a run's positions come from
public enum TrackingSource
{
    Phone,      // the runner's phone posts them, worked out on the phone
    Tracker     // their linked GPS tracker reports them, worked out on the server
}

// One run: a single runner's tracked (or manually added) attempt at an
// event series. Called an "event" in code for history's sake; the app calls it a run.
public class Event
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    // Null only for runs added by hand, which have no course or GPS track
    public Guid? RouteId { get; set; }

    public Guid SeriesId { get; set; }

    public Guid? GroupId { get; set; }

    // Added after the fact from a watch or chip time, rather than tracked live
    public bool IsManual { get; set; }

    // Distance of a manual run; tracked runs use their route's
    public double? DistanceMeters { get; set; }

    // When this run's splits were last saved to RunSplits
    public DateTime? SplitsComputedAt { get; set; }

    // Soft delete: hidden everywhere, kept so it could be restored later
    public DateTime? DeletedAt { get; set; }

    public string EventCode { get; set; } = string.Empty;

    public TrackingSource TrackingSource { get; set; } = TrackingSource.Phone;

    // The tracker a Tracker run listens to. Not a foreign key: unlinking a
    // tracker leaves the runs it tracked alone.
    public Guid? TrackerId { get; set; }

    public EventStatus Status { get; set; } = EventStatus.Pending;

    public CancelReason? CancelReason { get; set; }

    public int? TargetTimeSeconds { get; set; }

    public int? PrTimeSeconds { get; set; }

    // Only meaningful alongside a target time
    public PaceStrategy? PaceStrategy { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? StartedAt { get; set; }

    public DateTime? FinishedAt { get; set; }

    public DateTime? EndedAt { get; set; }

    public User User { get; set; } = null!;

    public Route? Route { get; set; }

    public EventSeries Series { get; set; } = null!;

    public RaceGroup? Group { get; set; }

    public ICollection<EventLocation> Locations { get; set; } = [];

    public ICollection<RunSplit> Splits { get; set; } = [];

    public ICollection<SplitFlag> SplitFlags { get; set; } = [];
}