namespace RunScope.Core.Models;

public enum SplitUnit
{
    Mile,
    Kilometer
}

// One mile or kilometer of a finished run, saved when the run ends so an
// event's fastest splits are a quick lookup. Both units are kept.
public class RunSplit
{
    public Guid Id { get; set; }

    public Guid EventId { get; set; }

    public SplitUnit Unit { get; set; }

    public int Index { get; set; }              // 1-based

    public double DistanceMeters { get; set; }  // a full unit, or less for the last leg

    public double Seconds { get; set; }

    public bool IsFull { get; set; }            // only full splits can be gold

    public Event Event { get; set; } = null!;
}
