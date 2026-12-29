using AsyncFileProcessing.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace AsyncFileProcessing.Shared.Persistence;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<FileRecord> Files => Set<FileRecord>();
    public DbSet<ProcessingJob> Jobs => Set<ProcessingJob>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FileRecord>(entity =>
        {
            entity.ToTable("files");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.OriginalFileName).IsRequired().HasMaxLength(260);
            entity.Property(x => x.StoredFileName).IsRequired().HasMaxLength(320);
            entity.Property(x => x.ContentType).IsRequired().HasMaxLength(150);
            entity.Property(x => x.StoragePath).IsRequired().HasMaxLength(500);

            entity.HasIndex(x => x.CreatedAt);
        });

        modelBuilder.Entity<ProcessingJob>(entity =>
        {
            entity.ToTable("processing_jobs");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.ProcessingType).HasConversion<string>().HasMaxLength(40);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(40);
            entity.Property(x => x.OptionsJson).HasMaxLength(2000);
            entity.Property(x => x.ResultPath).HasMaxLength(500);
            entity.Property(x => x.ResultFileName).HasMaxLength(260);
            entity.Property(x => x.ResultContentType).HasMaxLength(150);
            entity.Property(x => x.ErrorMessage).HasMaxLength(2000);
            entity.Property(x => x.CorrelationId).IsRequired().HasMaxLength(100);

            entity.HasOne(x => x.File)
                .WithMany(f => f.Jobs)
                .HasForeignKey(x => x.FileId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(x => x.FileId);
            entity.HasIndex(x => x.Status);
            entity.HasIndex(x => new { x.IsPublished, x.Status });
            entity.HasIndex(x => x.CorrelationId);
            entity.HasIndex(x => x.CreatedAt);
        });
    }
}
