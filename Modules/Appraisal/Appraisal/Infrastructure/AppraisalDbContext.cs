using Appraisal.Domain.Appraisals.Hypothesis;
using Appraisal.Domain.Appraisals.Hypothesis.CostItems;
using Appraisal.Domain.Appraisals.Hypothesis.Uploads;
using Appraisal.Domain.Appraisals.Income;
using Appraisal.Domain.ComparativeAnalysis;
using Appraisal.Domain.Evaluations;
using Appraisal.Domain.Invoices;
using Shared.Data.Outbox;
using Shared.Scheduling;

using Appraisal.Domain.UnitTickets;

namespace Appraisal.Infrastructure;

public class AppraisalDbContext : DbContext
{
    public AppraisalDbContext(DbContextOptions<AppraisalDbContext> options) : base(options)
    {
    }

    // =====================================================
    // Core Entities
    // =====================================================
    public DbSet<Domain.Appraisals.Appraisal> Appraisals => Set<Domain.Appraisals.Appraisal>();
    public DbSet<AppraisalProperty> AppraisalProperties => Set<AppraisalProperty>();
    public DbSet<PropertyGroup> PropertyGroups => Set<PropertyGroup>();
    public DbSet<PropertyGroupItem> PropertyGroupItems => Set<PropertyGroupItem>();
    public DbSet<AppraisalAssignment> AppraisalAssignments => Set<AppraisalAssignment>();
    public DbSet<ExternalEngagementCycle> ExternalEngagementCycles => Set<ExternalEngagementCycle>();

    // =====================================================
    // Evaluation Entities
    // =====================================================
    public DbSet<AppraisalEvaluation> AppraisalEvaluations => Set<AppraisalEvaluation>();
    public DbSet<EvaluationCriteriaConfig> EvaluationCriteriaConfigs => Set<EvaluationCriteriaConfig>();

    // =====================================================
    // Property Detail Entities
    // =====================================================
    public DbSet<LandAppraisalDetail> LandAppraisalDetails => Set<LandAppraisalDetail>();
    public DbSet<BuildingAppraisalDetail> BuildingAppraisalDetails => Set<BuildingAppraisalDetail>();
    public DbSet<CondoAppraisalDetail> CondoAppraisalDetails => Set<CondoAppraisalDetail>();
    public DbSet<VehicleAppraisalDetail> VehicleAppraisalDetails => Set<VehicleAppraisalDetail>();
    public DbSet<VesselAppraisalDetail> VesselAppraisalDetails => Set<VesselAppraisalDetail>();
    public DbSet<MachineryAppraisalDetail> MachineryAppraisalDetails => Set<MachineryAppraisalDetail>();
    public DbSet<MachineryAppraisalSummary> MachineryAppraisalSummaries => Set<MachineryAppraisalSummary>();
    public DbSet<AppraisalReportBook> AppraisalReportBooks => Set<AppraisalReportBook>();
    public DbSet<AppraisalReportSection> AppraisalReportSections => Set<AppraisalReportSection>();

    // =====================================================
    // Valuation Entities
    // =====================================================
    public DbSet<ValuationAnalysis> ValuationAnalyses => Set<ValuationAnalysis>();

    // =====================================================
    // Market Comparables
    // =====================================================
    public DbSet<MarketComparable> MarketComparables => Set<MarketComparable>();
    public DbSet<AppraisalComparable> AppraisalComparables => Set<AppraisalComparable>();
    public DbSet<ComparableAdjustment> ComparableAdjustments => Set<ComparableAdjustment>();
    public DbSet<AdjustmentTypeLookup> AdjustmentTypeLookups => Set<AdjustmentTypeLookup>();

    // =====================================================
    // Market Comparable Templates (EAV System)
    // =====================================================
    public DbSet<MarketComparableTemplate> MarketComparableTemplates => Set<MarketComparableTemplate>();

    public DbSet<MarketComparableTemplateFactor> MarketComparableTemplateFactors =>
        Set<MarketComparableTemplateFactor>();

    public DbSet<MarketComparableFactor> MarketComparableFactors => Set<MarketComparableFactor>();
    public DbSet<MarketComparableData> MarketComparableData => Set<MarketComparableData>();
    public DbSet<MarketComparableImage> MarketComparableImages => Set<MarketComparableImage>();

    // =====================================================
    // Review & Committee Entities
    // =====================================================
    public DbSet<AppraisalReview> AppraisalReviews => Set<AppraisalReview>();
    public DbSet<AppraisalDecision> AppraisalDecisions => Set<AppraisalDecision>();
    public DbSet<AssignmentEmail> AssignmentEmails => Set<AssignmentEmail>();
    public DbSet<Committee> Committees => Set<Committee>();
    public DbSet<CommitteeMember> CommitteeMembers => Set<CommitteeMember>();
    public DbSet<CommitteeApprovalCondition> CommitteeApprovalConditions => Set<CommitteeApprovalCondition>();
    public DbSet<CommitteeVote> CommitteeVotes => Set<CommitteeVote>();
    public DbSet<CommitteeThreshold> CommitteeThresholds => Set<CommitteeThreshold>();

    // =====================================================
    // Fee & Gallery Entities
    // =====================================================
    public DbSet<AppraisalFee> AppraisalFees => Set<AppraisalFee>();
    public DbSet<AppraisalFeeItem> AppraisalFeeItems => Set<AppraisalFeeItem>();
    public DbSet<AppraisalFeePaymentHistory> AppraisalFeePaymentHistories => Set<AppraisalFeePaymentHistory>();
    public DbSet<AppraisalGallery> AppraisalGallery => Set<AppraisalGallery>();
    public DbSet<PropertyPhotoMapping> PropertyPhotoMappings => Set<PropertyPhotoMapping>();
    public DbSet<GalleryPhotoTopicMapping> GalleryPhotoTopicMappings => Set<GalleryPhotoTopicMapping>();
    public DbSet<PhotoTopic> PhotoTopics => Set<PhotoTopic>();

    // =====================================================
    // Settings & Rules
    // =====================================================
    public DbSet<AppraisalSettings> AppraisalSettings => Set<AppraisalSettings>();
    // AutoAssignmentRules moved to the Workflow module (workflow.AutoAssignmentRules) — routing is
    // a Workflow concern and the table here was never read at runtime.
    public DbSet<FeeStructure> FeeStructures => Set<FeeStructure>();

    // =====================================================
    // Quotation Entities
    // =====================================================
    public DbSet<QuotationRequest> QuotationRequests => Set<QuotationRequest>();
    public DbSet<QuotationRequestItem> QuotationRequestItems => Set<QuotationRequestItem>();
    public DbSet<QuotationRequestAppraisal> QuotationRequestAppraisals => Set<QuotationRequestAppraisal>();
    public DbSet<QuotationInvitation> QuotationInvitations => Set<QuotationInvitation>();
    public DbSet<CompanyQuotation> CompanyQuotations => Set<CompanyQuotation>();
    public DbSet<CompanyQuotationItem> CompanyQuotationItems => Set<CompanyQuotationItem>();
    public DbSet<QuotationNegotiation> QuotationNegotiations => Set<QuotationNegotiation>();
    public DbSet<QuotationSharedDocument> QuotationSharedDocuments => Set<QuotationSharedDocument>();
    public DbSet<QuotationDocument> QuotationDocuments => Set<QuotationDocument>();
    public DbSet<QuotationActivityLog> QuotationActivityLogs => Set<QuotationActivityLog>();
    public DbSet<QuotationEmail> QuotationEmails => Set<QuotationEmail>();

    // =====================================================
    // Appointment Entities (part of Appraisal aggregate)
    // =====================================================
    public DbSet<Appointment> Appointments => Set<Appointment>();
    public DbSet<AppointmentHistory> AppointmentHistories => Set<AppointmentHistory>();

    // =====================================================
    // Pricing Entities (part of Appraisal aggregate)
    // =====================================================
    public DbSet<PricingAnalysis> PricingAnalyses => Set<PricingAnalysis>();
    public DbSet<PricingAnalysisDocument> PricingAnalysisDocuments => Set<PricingAnalysisDocument>();
    public DbSet<PricingAnalysisApproach> PricingAnalysisApproaches => Set<PricingAnalysisApproach>();
    public DbSet<PricingAnalysisMethod> PricingAnalysisMethods => Set<PricingAnalysisMethod>();
    public DbSet<PricingComparableLink> PricingComparableLinks => Set<PricingComparableLink>();
    public DbSet<PricingCalculation> PricingCalculations => Set<PricingCalculation>();
    public DbSet<PricingFactorScore> PricingFactorScores => Set<PricingFactorScore>();
    public DbSet<PricingFinalValue> PricingFinalValues => Set<PricingFinalValue>();
    public DbSet<PricingComparativeFactor> PricingComparativeFactors => Set<PricingComparativeFactor>();
    public DbSet<PricingRsqResult> PricingRsqResults => Set<PricingRsqResult>();
    public DbSet<MachineCostItem> MachineCostItems => Set<MachineCostItem>();
    public DbSet<LeaseholdAnalysis> LeaseholdAnalyses => Set<LeaseholdAnalysis>();
    public DbSet<LeaseholdLandGrowthPeriod> LeaseholdLandGrowthPeriods => Set<LeaseholdLandGrowthPeriod>();
    public DbSet<LeaseholdCalculationDetail> LeaseholdCalculationDetails => Set<LeaseholdCalculationDetail>();
    public DbSet<ProfitRentAnalysis> ProfitRentAnalyses => Set<ProfitRentAnalysis>();
    public DbSet<ProfitRentGrowthPeriod> ProfitRentGrowthPeriods => Set<ProfitRentGrowthPeriod>();
    public DbSet<ProfitRentCalculationDetail> ProfitRentCalculationDetails => Set<ProfitRentCalculationDetail>();
    public DbSet<IncomeAnalysis> IncomeAnalyses => Set<IncomeAnalysis>();
    public DbSet<IncomeSection> IncomeSections => Set<IncomeSection>();
    public DbSet<IncomeCategory> IncomeCategories => Set<IncomeCategory>();
    public DbSet<IncomeAssumption> IncomeAssumptions => Set<IncomeAssumption>();

    // =====================================================
    // Hypothesis Analysis Entities
    // =====================================================
    public DbSet<HypothesisAnalysis> HypothesisAnalyses => Set<HypothesisAnalysis>();
    public DbSet<HypothesisUnitDetailUpload> HypothesisUnitDetailUploads => Set<HypothesisUnitDetailUpload>();
    public DbSet<LandBuildingUnitRow> HypothesisLandBuildingUnitRows => Set<LandBuildingUnitRow>();
    public DbSet<CondominiumUnitRow> HypothesisCondominiumUnitRows => Set<CondominiumUnitRow>();
    public DbSet<HypothesisCostItem> HypothesisCostItems => Set<HypothesisCostItem>();
    public DbSet<HypothesisModelBuildingMapping> HypothesisModelBuildingMappings => Set<HypothesisModelBuildingMapping>();

    // =====================================================
    // Comparative Analysis Templates
    // =====================================================
    public DbSet<ComparativeAnalysisTemplate> ComparativeAnalysisTemplates => Set<ComparativeAnalysisTemplate>();

    public DbSet<ComparativeAnalysisTemplateFactor> ComparativeAnalysisTemplateFactors =>
        Set<ComparativeAnalysisTemplateFactor>();

    // =====================================================
    // Project Aggregate (unified Block-Condo + Block-Village)
    // =====================================================
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectTower> ProjectTowers => Set<ProjectTower>();
    public DbSet<ProjectTowerImage> ProjectTowerImages => Set<ProjectTowerImage>();
    public DbSet<ProjectModel> ProjectModels => Set<ProjectModel>();
    public DbSet<ProjectModelImage> ProjectModelImages => Set<ProjectModelImage>();
    public DbSet<ProjectUnit> ProjectUnits => Set<ProjectUnit>();
    public DbSet<ProjectUnitPrice> ProjectUnitPrices => Set<ProjectUnitPrice>();
    public DbSet<ProjectUnitUpload> ProjectUnitUploads => Set<ProjectUnitUpload>();
    public DbSet<ProjectUnitOverride> ProjectUnitOverrides => Set<ProjectUnitOverride>();
    public DbSet<ProjectUnitChangeHistory> ProjectUnitChangeHistories => Set<ProjectUnitChangeHistory>();
    public DbSet<UnitTicket> UnitTickets => Set<UnitTicket>();
    public DbSet<UnitTicketUnit> UnitTicketUnits => Set<UnitTicketUnit>();
    public DbSet<ProjectPricingAssumption> ProjectPricingAssumptions => Set<ProjectPricingAssumption>();
    public DbSet<ProjectLand> ProjectLands => Set<ProjectLand>();

    // =====================================================
    // Supporting Entities (part of Appraisal aggregate)
    // =====================================================
    public DbSet<LandTitle> LandTitles => Set<LandTitle>();

    // BuildingDepreciationDetail removed - now owned by BuildingAppraisalDetail via OwnsMany
    // BuildingAppraisalSurface removed - now owned by BuildingAppraisalDetail via OwnsMany
    public DbSet<CondoAppraisalAreaDetail> CondoAppraisalAreaDetails => Set<CondoAppraisalAreaDetail>();
    public DbSet<LawAndRegulation> LawAndRegulations => Set<LawAndRegulation>();
    public DbSet<LawAndRegulationImage> LawAndRegulationImages => Set<LawAndRegulationImage>();

    // =====================================================
    // Invoice Entities
    // =====================================================
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceItem> InvoiceItems => Set<InvoiceItem>();

    // =====================================================
    // Appendix Entities
    // =====================================================
    public DbSet<AppendixType> AppendixTypes => Set<AppendixType>();
    public DbSet<AppraisalAppendix> AppraisalAppendices => Set<AppraisalAppendix>();
    public DbSet<AppendixDocument> AppendixDocuments => Set<AppendixDocument>();

    // =====================================================
    // Valuation Document Checklist Entities
    // =====================================================
    public DbSet<AppraisalDocument> AppraisalDocuments => Set<AppraisalDocument>();

    // =====================================================
    // Supporting Data Maintenance
    // =====================================================
    public DbSet<Domain.SupportingDataMaintenance.SupportingData> SupportingData => Set<Domain.SupportingDataMaintenance.SupportingData>();
    public DbSet<Domain.SupportingDataMaintenance.SupportingDataDetail> SupportingDataDetails => Set<Domain.SupportingDataMaintenance.SupportingDataDetail>();
    public DbSet<Domain.SupportingDataMaintenance.SupportingDataDetailImage> SupportingDataDetailImages => Set<Domain.SupportingDataMaintenance.SupportingDataDetailImage>();

    // =====================================================
    // Legacy Migration — Asset Summary (read-only)
    // =====================================================
    public DbSet<Domain.Appraisals.AssetSummary> AssetSummaries => Set<Domain.Appraisals.AssetSummary>();
    public DbSet<Domain.Appraisals.AssetSummaryGroup> AssetSummaryGroups => Set<Domain.Appraisals.AssetSummaryGroup>();

    // =====================================================
    // Admin Data Correction — audit trail (append-only)
    // =====================================================
    /// <summary>Fire-insurance coverage rates (reference data), keyed by rate code.</summary>
    public DbSet<Domain.Appraisals.FireInsuranceRate> FireInsuranceRates =>
        Set<Domain.Appraisals.FireInsuranceRate>();

    public DbSet<Domain.Appraisals.AppraisalPropertyCorrectionLog> AppraisalPropertyCorrectionLogs =>
        Set<Domain.Appraisals.AppraisalPropertyCorrectionLog>();

    public DbSet<Domain.Appraisals.AppraisalSuspensionLog> AppraisalSuspensionLogs =>
        Set<Domain.Appraisals.AppraisalSuspensionLog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Set default schema
        modelBuilder.HasDefaultSchema("appraisal");

        // Apply global conventions (audit fields, etc.)
        modelBuilder.ApplyGlobalConventions();

        // Apply all entity configurations from this assembly
        modelBuilder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());

        // Soft delete query filter for new Appraisal aggregate
        modelBuilder.Entity<Domain.Appraisals.Appraisal>()
            .HasQueryFilter(a => !a.SoftDelete.IsDeleted);

        modelBuilder.Entity<AppraisalAssignment>()
            .HasQueryFilter(a =>
                a.AssignmentStatus != AssignmentStatus.Rejected && a.AssignmentStatus != AssignmentStatus.Cancelled);


        modelBuilder.Entity<MarketComparable>()
            .HasQueryFilter(m => !m.SoftDelete.IsDeleted);

        // Integration event outbox for reliable messaging
        modelBuilder.AddIntegrationEventOutbox();

        // Per-module recurring-job schedule table (appraisal.JobSchedules)
        modelBuilder.AddJobSchedules();

        base.OnModelCreating(modelBuilder);
    }
}