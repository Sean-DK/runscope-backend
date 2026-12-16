namespace RunScope.Core.Models;

// A group race links several runners' events together so spectators can
// follow everyone on one map. Each runner still has their own Event (own
// code, own tracking, own route copy); the group is just the link between them.
public class RaceGroup
{
    public Guid Id { get; set; }

    public DateTime CreatedAt { get; set; }

    public ICollection<Event> Events { get; set; } = [];
}
