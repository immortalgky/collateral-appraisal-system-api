namespace Appraisal.Infrastructure.Configurations;

public class AppraisalReportBookConfiguration : IEntityTypeConfiguration<AppraisalReportBook>
{
    public void Configure(EntityTypeBuilder<AppraisalReportBook> builder)
    {
        builder.ToTable("AppraisalReportBooks");

        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).HasDefaultValueSql("NEWSEQUENTIALID()").ValueGeneratedNever();

        // 1:1 with Appraisal via unique index
        builder.Property(e => e.AppraisalId).IsRequired();
        builder.HasIndex(e => e.AppraisalId).IsUnique();

        builder.Property(e => e.ReportFormat)
            .IsRequired()
            .HasMaxLength(10)
            .HasDefaultValue(ReportFormats.Full);

        builder.Property(e => e.HiddenPartKeys).HasMaxLength(AppraisalReportBook.MaxHiddenPartKeysLength);
        builder.Ignore(e => e.HiddenParts);

        builder.HasMany(b => b.Sections)
            .WithOne()
            .HasForeignKey(s => s.AppraisalReportBookId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Navigation(b => b.Sections)
            .UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}
