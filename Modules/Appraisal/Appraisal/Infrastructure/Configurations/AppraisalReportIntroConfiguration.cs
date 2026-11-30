namespace Appraisal.Infrastructure.Configurations;

public class AppraisalReportIntroConfiguration : IEntityTypeConfiguration<AppraisalReportIntro>
{
    public void Configure(EntityTypeBuilder<AppraisalReportIntro> builder)
    {
        builder.ToTable("AppraisalReportIntros");

        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).HasDefaultValueSql("NEWSEQUENTIALID()").ValueGeneratedNever();

        // 1:1 with Appraisal via unique index
        builder.Property(e => e.AppraisalId).IsRequired();
        builder.HasIndex(e => e.AppraisalId).IsUnique();

        // Report-only free text (same lengths the machinery summary had for these columns)
        builder.Property(e => e.Assignment).HasMaxLength(4000);
        builder.Property(e => e.ValuationPurpose).HasMaxLength(4000);
        builder.Property(e => e.PropertyCharacteristics).HasMaxLength(4000);
    }
}
