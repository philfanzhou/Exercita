using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using System.Text.Json;
using Exercita.Database.Entities;

namespace Exercita.Database;

public partial class HomeworkDbContext : DbContext
{
    public HomeworkDbContext(DbContextOptions<HomeworkDbContext> options) : base(options)
    {
    }

    public DbSet<PracticeDocument> PracticeDocuments => Set<PracticeDocument>();
    public DbSet<WorksheetEntity> Worksheets => Set<WorksheetEntity>();
    public DbSet<HomeworkEntity> Homeworks { get; set; } = null!;
    public DbSet<HomeworkDetailEntity> HomeworkDetails { get; set; } = null!;
    public DbSet<HomeworkProcessLogEntity> HomeworkProcessLogs { get; set; } = null!;
    public DbSet<HomeworkDailySubmissionEntity> HomeworkDailySubmissions { get; set; } = null!;
    public DbSet<HomeworkAnnotationEntity> HomeworkAnnotations { get; set; } = null!;

    public DbSet<HomeworkAttachmentEntity> HomeworkAttachments { get; set; } = null!;
    public DbSet<HomeworkImageCleanupEntity> HomeworkImageCleanup { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<HomeworkEntity>(entity =>
        {
            entity.HasQueryFilter(e => e.DeletedAt == null && e.HomeworkType != Exercita.Domain.Models.Practice.Kind);
            entity.HasIndex(e => e.StudentId);
            entity.HasIndex(e => new { e.StudentId, e.Subject, e.Status });
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.CreatedAt);
            entity.HasIndex(e => e.HomeworkType);
            entity.HasIndex(e => e.TeacherId);
            entity.HasIndex(e => new { e.TeacherId, e.HomeworkType, e.CreatedAt });
            entity.HasIndex(e => e.BatchId);

            entity.HasOne<HomeworkDetailEntity>()
                  .WithOne(d => d.Homework)
                  .HasForeignKey<HomeworkDetailEntity>(d => d.HomeworkId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<HomeworkAttachmentEntity>(entity =>
        {
            entity.HasIndex(e => new { e.HomeworkId, e.SortOrder });
            entity.HasOne<HomeworkEntity>().WithMany().HasForeignKey(e => e.HomeworkId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<HomeworkDetailEntity>(entity =>
        {
            // Use the filtered homework set so direct child queries follow the same visibility rules as joins.
            entity.HasQueryFilter(e => Homeworks.Any(h => h.Id == e.HomeworkId));
            entity.HasIndex(e => e.HomeworkId);

            ConfigureImagePaths(entity.Property(e => e.ImagePaths));
        });

        modelBuilder.Entity<HomeworkProcessLogEntity>(entity =>
        {
            entity.HasQueryFilter(e => Homeworks.Any(h => h.Id == e.HomeworkId));
            entity.HasIndex(e => new { e.HomeworkId, e.CreatedAt });
            entity.HasIndex(e => e.CreatedAt);

            entity.HasOne(e => e.Homework)
                  .WithMany()
                  .HasForeignKey(e => e.HomeworkId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<HomeworkDailySubmissionEntity>(entity =>
        {
            entity.HasQueryFilter(e => Homeworks.Any(h => h.Id == e.HomeworkId));
            entity.HasIndex(e => new { e.HomeworkId, e.StudentId, e.SubDate })
                  .IsUnique();
            entity.HasIndex(e => new { e.HomeworkId, e.StudentId });

            entity.HasOne(e => e.Homework)
                  .WithMany()
                  .HasForeignKey(e => e.HomeworkId)
                  .OnDelete(DeleteBehavior.Cascade);

            ConfigureImagePaths(entity.Property(e => e.ImagePaths));
        });

        modelBuilder.Entity<HomeworkAnnotationEntity>(entity =>
        {
            entity.HasQueryFilter(e => Homeworks.Any(h => h.Id == e.HomeworkId));
            entity.HasIndex(e => new { e.HomeworkId, e.SourceImagePath }).IsUnique();
            entity.HasOne(e => e.Homework).WithMany().HasForeignKey(e => e.HomeworkId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(e => e.EditToken).IsConcurrencyToken();
        });
    }

    private static void ConfigureImagePaths(PropertyBuilder<List<string>> property)
    {
        var imagePathsComparer = new ValueComparer<List<string>>(
            (c1, c2) => c1 != null && c2 != null && c1.SequenceEqual(c2),
            c => c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
            c => c.ToList());

        property
            .HasConversion(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new List<string>())
            .Metadata.SetValueComparer(imagePathsComparer);
    }
}
