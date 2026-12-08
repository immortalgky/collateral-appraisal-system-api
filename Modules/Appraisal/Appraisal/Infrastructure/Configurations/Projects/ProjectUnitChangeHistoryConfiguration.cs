namespace Appraisal.Infrastructure.Configurations.Projects;

public class ProjectUnitChangeHistoryConfiguration : IEntityTypeConfiguration<ProjectUnitChangeHistory>
{
    public void Configure(EntityTypeBuilder<ProjectUnitChangeHistory> builder)
    {
        builder.ToTable("ProjectUnitChangeHistory");

        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();

        // History outlives a unit replace, so there is no FK to ProjectUnits — it is an audit trail.
        builder.HasIndex(e => new { e.AppraisalId, e.ProjectUnitId });

        builder.Property(e => e.Field).IsRequired().HasMaxLength(50);
        builder.Property(e => e.OldValue).HasMaxLength(1000);
        builder.Property(e => e.NewValue).HasMaxLength(1000);
        builder.Property(e => e.Source).IsRequired().HasMaxLength(10);
        builder.Property(e => e.ChangedBy).IsRequired().HasMaxLength(100);
        builder.Property(e => e.ChangedOn).IsRequired();
    }
}
