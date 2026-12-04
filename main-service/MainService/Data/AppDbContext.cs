using Microsoft.EntityFrameworkCore;

namespace MainService.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Recording> Recordings => Set<Recording>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<Transcript> Transcripts => Set<Transcript>();
    public DbSet<Summary> Summaries => Set<Summary>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Recording>().HasOne(r => r.Job).WithOne(j => j.Recording!)
            .HasForeignKey<Job>(j => j.RecordingId);
        b.Entity<Recording>().HasOne(r => r.Transcript).WithOne(t => t.Recording!)
            .HasForeignKey<Transcript>(t => t.RecordingId);
        b.Entity<Recording>().HasOne(r => r.Summary).WithOne(s => s.Recording!)
            .HasForeignKey<Summary>(s => s.RecordingId);
    }
}
