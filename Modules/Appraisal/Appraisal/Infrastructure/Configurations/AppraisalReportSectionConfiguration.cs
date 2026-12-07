namespace Appraisal.Infrastructure.Configurations;

public class AppraisalReportSectionConfiguration : IEntityTypeConfiguration<AppraisalReportSection>
{
    public void Configure(EntityTypeBuilder<AppraisalReportSection> builder)
    {
        builder.ToTable("AppraisalReportSections");

        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).HasDefaultValueSql("NEWSEQUENTIALID()").ValueGeneratedNever();

        builder.Property(e => e.AppraisalReportBookId).IsRequired();
        builder.Property(e => e.Title).IsRequired().HasMaxLength(AppraisalReportSection.MaxTitleLength);
        // TipTap document; size (512 KB) and node whitelist are enforced by ReportSectionContent.
        builder.Property(e => e.ContentJson).IsRequired();
        builder.Property(e => e.AnchorPartKey).IsRequired().HasMaxLength(AppraisalReportSection.MaxKeyLength);
        builder.Property(e => e.ReplacesPartKey).HasMaxLength(AppraisalReportSection.MaxKeyLength);
        builder.Property(e => e.StartNewPage).IsRequired().HasDefaultValue(true);
        builder.Property(e => e.Orientation).IsRequired().HasMaxLength(10).HasDefaultValue(AppraisalReportSection.Portrait);
        builder.Property(e => e.SortOrder).IsRequired();

        builder.HasIndex(e => e.AppraisalReportBookId);

        // One replacement per part, enforced in the aggregate and, against a race, here.
        builder.HasIndex(e => new { e.AppraisalReportBookId, e.ReplacesPartKey })
            .IsUnique()
            .HasFilter("[ReplacesPartKey] IS NOT NULL")
            .HasDatabaseName("UX_AppraisalReportSections_Book_ReplacesPartKey");
    }
}
