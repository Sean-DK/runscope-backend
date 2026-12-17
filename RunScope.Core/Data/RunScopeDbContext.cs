using Microsoft.EntityFrameworkCore;
using RunScope.Core.Models;

namespace RunScope.Core.Data;

public class RunScopeDbContext(DbContextOptions<RunScopeDbContext> options)
    : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Route> Routes => Set<Route>();
    public DbSet<RouteWaypoint> RouteWaypoints => Set<RouteWaypoint>();
    public DbSet<RouteSegment> RouteSegments => Set<RouteSegment>();
    public DbSet<Event> Events => Set<Event>();
    public DbSet<EventLocation> EventLocations => Set<EventLocation>();
    public DbSet<OneTimeToken> OneTimeTokens => Set<OneTimeToken>();
    public DbSet<PersonalRecord> PersonalRecords => Set<PersonalRecord>();
    public DbSet<RaceGroup> RaceGroups => Set<RaceGroup>();
    public DbSet<EventSeries> EventSeries => Set<EventSeries>();
    public DbSet<RunSplit> RunSplits => Set<RunSplit>();
    public DbSet<SplitFlag> SplitFlags => Set<SplitFlag>();
    public DbSet<Tracker> Trackers => Set<Tracker>();
    public DbSet<TrackerCommand> TrackerCommands => Set<TrackerCommand>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<User>(e =>
        {
            e.HasKey(u => u.Id);
            e.HasIndex(u => u.GoogleId).IsUnique();
            e.HasIndex(u => u.Email).IsUnique();
            e.Property(u => u.Id).ValueGeneratedOnAdd();
        });

        modelBuilder.Entity<Route>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).ValueGeneratedOnAdd();
            e.HasOne(r => r.User)
                .WithMany(u => u.Routes)
                .HasForeignKey(r => r.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RouteWaypoint>(e =>
        {
            e.HasKey(w => w.Id);
            e.Property(w => w.Id).ValueGeneratedOnAdd();
            e.HasOne(w => w.Route)
                .WithMany(r => r.Waypoints)
                .HasForeignKey(w => w.RouteId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RouteSegment>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).ValueGeneratedOnAdd();
            e.HasOne(s => s.Route)
                .WithMany(r => r.Segments)
                .HasForeignKey(s => s.RouteId)
                .OnDelete(DeleteBehavior.Cascade);
            e.Property(s => s.PathJson).HasColumnType("nvarchar(max)");
        });

        modelBuilder.Entity<Event>(e =>
        {
            e.HasKey(ev => ev.Id);
            e.Property(ev => ev.Id).ValueGeneratedOnAdd();
            e.HasIndex(ev => ev.EventCode).IsUnique();
            e.Property(ev => ev.Status).HasConversion<string>();
            e.Property(ev => ev.CancelReason).HasConversion<string>();
            e.Property(ev => ev.PaceStrategy).HasConversion<string>().HasMaxLength(16);
            e.Property(ev => ev.TrackingSource).HasConversion<string>().HasMaxLength(16)
                .HasDefaultValue(TrackingSource.Phone).ValueGeneratedNever();
            e.HasIndex(ev => ev.TrackerId);
            e.HasOne(ev => ev.User)
                .WithMany(u => u.Events)
                .HasForeignKey(ev => ev.UserId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(ev => ev.Route)
                .WithMany(r => r.Events)
                .HasForeignKey(ev => ev.RouteId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(ev => ev.Group)
                .WithMany(g => g.Events)
                .HasForeignKey(ev => ev.GroupId)
                .OnDelete(DeleteBehavior.SetNull);
            e.HasOne(ev => ev.Series)
                .WithMany(s => s.Runs)
                .HasForeignKey(ev => ev.SeriesId)
                .OnDelete(DeleteBehavior.Restrict);
            // Deleted runs drop out of every query; IgnoreQueryFilters() to reach them
            e.HasQueryFilter(ev => ev.DeletedAt == null);
        });

        modelBuilder.Entity<EventSeries>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).ValueGeneratedOnAdd();
            e.Property(s => s.Name).HasMaxLength(120);
            // The column defaults to Training so rows from before types existed get
            // one, but the app always says which type it means: without
            // ValueGeneratedNever, EF would take OneMile (the enum's zero) as
            // "not set" and let the database turn it into Training
            e.Property(s => s.Type).HasConversion<string>().HasMaxLength(16)
                .HasDefaultValue(EventType.Training).ValueGeneratedNever();
            e.HasIndex(s => new { s.UserId, s.Type });
            e.HasIndex(s => new { s.UserId, s.Name });
            e.HasQueryFilter(s => s.DeletedAt == null);
            e.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RunSplit>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).ValueGeneratedOnAdd();
            e.Property(s => s.Unit).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(s => new { s.EventId, s.Unit, s.Index });
            e.HasOne(s => s.Event)
                .WithMany(ev => ev.Splits)
                .HasForeignKey(s => s.EventId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SplitFlag>(e =>
        {
            e.HasKey(f => f.Id);
            e.Property(f => f.Id).ValueGeneratedOnAdd();
            e.HasIndex(f => f.EventId);
            e.HasOne(f => f.Event)
                .WithMany(ev => ev.SplitFlags)
                .HasForeignKey(f => f.EventId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Tracker>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).ValueGeneratedOnAdd();
            e.Property(t => t.Imei).HasMaxLength(15);
            e.HasIndex(t => t.Imei).IsUnique();
            // One tracker per runner, for now
            e.HasIndex(t => t.UserId).IsUnique();
            e.Property(t => t.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(t => t.ProtocolVersion).HasMaxLength(16);
            e.HasOne(t => t.User)
                .WithMany()
                .HasForeignKey(t => t.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TrackerCommand>(e =>
        {
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).ValueGeneratedOnAdd();
            e.Property(c => c.Kind).HasConversion<string>().HasMaxLength(16);
            e.Property(c => c.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(c => c.SerialNumber).HasMaxLength(4);
            e.HasIndex(c => new { c.TrackerId, c.Status });
            e.HasOne(c => c.Tracker)
                .WithMany(t => t.Commands)
                .HasForeignKey(c => c.TrackerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RaceGroup>(e =>
        {
            e.HasKey(g => g.Id);
            e.Property(g => g.Id).ValueGeneratedOnAdd();
        });

        modelBuilder.Entity<EventLocation>(e =>
        {
            e.HasKey(l => l.Id);
            e.Property(l => l.Id).ValueGeneratedOnAdd();
            e.HasOne(l => l.Event)
                .WithMany(ev => ev.Locations)
                .HasForeignKey(l => l.EventId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(l => new { l.EventId, l.Timestamp });
        });

        modelBuilder.Entity<OneTimeToken>(e =>
        {
            e.HasKey(t => t.Id);
            e.HasIndex(t => t.Token).IsUnique();
            e.HasOne(t => t.User)
                .WithMany()
                .HasForeignKey(t => t.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PersonalRecord>(e =>
        {
            e.HasKey(pr => pr.Id);
            e.Property(pr => pr.Id).ValueGeneratedOnAdd();
            // One PR per distance per user
            e.HasIndex(pr => new { pr.UserId, pr.Distance }).IsUnique();
            e.Property(pr => pr.Distance).HasConversion<string>();
            e.HasOne(pr => pr.User)
                .WithMany()
                .HasForeignKey(pr => pr.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}