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

public class Event
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public Guid RouteId { get; set; }

    public Guid? GroupId { get; set; }

    public string EventCode { get; set; } = string.Empty;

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

    public Route Route { get; set; } = null!;

    public RaceGroup? Group { get; set; }

    public ICollection<EventLocation> Locations { get; set; } = [];
}