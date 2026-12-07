namespace Appraisal.Infrastructure.Configurations.Projects;

public class ProjectUnitOverrideConfiguration : IEntityTypeConfiguration<ProjectUnitOverride>
{
    public void Configure(EntityTypeBuilder<ProjectUnitOverride> builder)
    {
        builder.ToTable("ProjectUnitOverrides");

        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();

        // One override row per unit; removing the unit removes its override.
        builder.Property(e => e.ProjectUnitId).IsRequired();
        builder.HasIndex(e => e.ProjectUnitId).IsUnique();
        builder.HasOne<ProjectUnit>()
            .WithOne()
            .HasForeignKey<ProjectUnitOverride>(e => e.ProjectUnitId)
            .OnDelete(DeleteBehavior.Cascade);

        // Each column matches the book column it overrides (Projects / ProjectUnits / ProjectTowers).
        builder.Property(e => e.ProjectName).HasMaxLength(500);
        builder.Property(e => e.RoomNumber).HasMaxLength(50);
        builder.Property(e => e.CondoRegistrationNumber).HasMaxLength(100);
        builder.Property(e => e.FloorNumber).HasMaxLength(10);
        builder.Property(e => e.UsableArea).HasPrecision(10, 2);
        builder.Property(e => e.BuildingNumber).HasMaxLength(200); // book value is ProjectUnits.TowerName
        builder.Property(e => e.BuildingRegisterNumber).HasMaxLength(100);
        builder.Property(e => e.PlotNumber).HasMaxLength(100);
        builder.Property(e => e.HouseNumber).HasMaxLength(100);
        builder.Property(e => e.LandArea).HasPrecision(10, 2);
    }
}
