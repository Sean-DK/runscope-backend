namespace RunScope.Core.Models;

// What kind of race an event is. Gold splits compare runs of the same type
// (every marathon against every marathon), so a new marathon can still beat
// your Akron splits. Training runs never count toward golds.
public enum EventType
{
    OneMile,
    FiveK,
    FiveMile,
    TenK,
    TenMile,
    HalfMarathon,
    FullMarathon,
    Relay,
    Custom,       // compared with Custom events of about the same distance
    Training,
}

// What runners call an "event" - e.g. Akron Marathon - holding every time
// they've run it. Each run (an Event row) picks its own route, so the course
// can change year to year while the history stays together. Belongs to one user.
public class EventSeries
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string Name { get; set; } = string.Empty;

    public EventType Type { get; set; } = EventType.Training;

    // Only for Custom: the race distance, used to match it with similar events
    public double? CustomDistanceMeters { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    // Soft delete: hidden everywhere, kept so it could be restored later
    public DateTime? DeletedAt { get; set; }

    public User User { get; set; } = null!;

    public ICollection<Event> Runs { get; set; } = [];
}
