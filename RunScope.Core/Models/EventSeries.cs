namespace RunScope.Core.Models;

// What runners call an "event" - e.g. Akron Marathon - holding every time
// they've run it. Each run (an Event row) picks its own route, so the course
// can change year to year while the history stays together. Belongs to one user.
public class EventSeries
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string Name { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    // Soft delete: hidden everywhere, kept so it could be restored later
    public DateTime? DeletedAt { get; set; }

    public User User { get; set; } = null!;

    public ICollection<Event> Runs { get; set; } = [];
}
