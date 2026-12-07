using Appraisal.Application.Features.Appraisals.Shared;
using Appraisal.Application.Features.BlockUnitMaintenance;
using Appraisal.Infrastructure.Search;
using Appraisal.Application.Features.Quotations.AutoAssign;
using Appraisal.Application.Features.Quotations.Shared;
using Appraisal.Application.Services;
using Appraisal.Domain.ComparativeAnalysis;
using Appraisal.Domain.Services;
using Appraisal.Infrastructure.BackgroundServices;
using Appraisal.Infrastructure.Repositories;
using Appraisal.Infrastructure.Seed;
// DocumentRequirement entities moved to Parameter module
using Shared.Data.Seed;
using Appraisal.Contracts.Services;
using Appraisal.Scheduling;
using Shared.Scheduling;
using Appraisal.Application.Features.Assignments.AssignmentEmails;
using Appraisal.Application.Features.Assignments.GetAssignmentDefaults;
using Appraisal.Infrastructure.FileAssignmentDefaults;

namespace Appraisal;

public static class AppraisalModule
{
    public static IServiceCollection AddAppraisalModule(this IServiceCollection services, IConfiguration configuration)
    {
        // Register DbContext
        services.AddDbContext<AppraisalDbContext>((sp, options) =>
        {
            options.AddInterceptors(sp.GetServices<ISaveChangesInterceptor>());
            options.UseSqlServer(configuration.GetConnectionString("Database"), sqlOptions =>
            {
                sqlOptions.MigrationsAssembly(typeof(AppraisalDbContext).Assembly.GetName().Name);
                sqlOptions.MigrationsHistoryTable("__EFMigrationsHistory", "appraisal");
            });
        });

        // Register Unit of Work
        services.AddScoped<IAppraisalUnitOfWork, AppraisalUnitOfWork>();
        services.AddScoped<IUnitTicketNumberGenerator, UnitTicketNumberGenerator>();

        // Decides whether the global-search statement carries its six address arms at all.
        // AddMemoryCache is idempotent — safe to call even if another module already called it.
        services.AddMemoryCache();
        services.AddScoped<IAddressNameSearch, AddressNameSearch>();

        // Register Aggregate Repositories (only aggregates have repositories)
        services.AddScoped<IProjectRepository, ProjectRepository>();

        // Block unit maintenance (overrides + sale status on the appraisal book)
        services.AddScoped<BlockUnitBookReader>();
        services.AddScoped<BlockUnitChangeWriter>();
        services.AddScoped<IAppraisalRepository, AppraisalRepository>();
        services.AddScoped<IPricingAnalysisRepository, PricingAnalysisRepository>();
        services.AddScoped<ICommitteeRepository, CommitteeRepository>();
        services.AddScoped<IMarketComparableRepository, MarketComparableRepository>();
        services.AddScoped<IAppraisalSettingsRepository, AppraisalSettingsRepository>();

        // Register Market Comparable Template repositories
        services.AddScoped<IMarketComparableTemplateRepository, MarketComparableTemplateRepository>();
        services.AddScoped<IMarketComparableFactorRepository, MarketComparableFactorRepository>();

        // Register Comparative Analysis Template repository
        services.AddScoped<IComparativeAnalysisTemplateRepository, ComparativeAnalysisTemplateRepository>();

        // Register additional aggregate repositories
        services.AddScoped<IQuotationRepository, QuotationRepository>();
        services.AddScoped<Appraisal.Domain.Invoices.IInvoiceRepository, InvoiceRepository>();

        // Register quotation activity logger (audit trail for quotation lifecycle)
        services.AddScoped<IQuotationActivityLogger, QuotationActivityLogger>();
        services.AddScoped<IQuotationAutoAssignStateReader, QuotationAutoAssignStateReader>();
        services.AddScoped<QuotationAssignmentGuard>();

        // Generates the quotation-summary PDF and links it to the quotation aggregate.
        services.AddScoped<IQuotationDocumentGenerator, QuotationDocumentGenerator>();

        // Register Gallery repository
        services.AddScoped<IAppraisalGalleryRepository, AppraisalGalleryRepository>();

        // Register Photo Topic repository
        services.AddScoped<IPhotoTopicRepository, PhotoTopicRepository>();

        // Register Law and Regulation repository
        services.AddScoped<ILawAndRegulationRepository, LawAndRegulationRepository>();

        // Register Appendix repository
        services.AddScoped<IAppraisalAppendixRepository, AppraisalAppendixRepository>();

        // Register Report Book repository
        services.AddScoped<IAppraisalReportBookRepository, AppraisalReportBookRepository>();

        // Register Appraisal Document (valuation document checklist) repository
        services.AddScoped<IAppraisalDocumentRepository, AppraisalDocumentRepository>();

        // Register Decision repository
        services.AddScoped<IAppraisalDecisionRepository, AppraisalDecisionRepository>();
        services.AddScoped<IAssignmentEmailRepository, AssignmentEmailRepository>();
        services.AddScoped<IAssignmentEmailCaseReader, AssignmentEmailCaseReader>();
        services.AddScoped<AssignmentEmailComposer>();
        services.AddScoped<AssignmentEmailDispatcher>();

        // Register Application Services
        services.AddScoped<IAppraisalCreationService, AppraisalCreationService>();
        services.AddScoped<IProjectSaveService, ProjectSaveService>();
        services.AddScoped<IAppraisalStatusService, AppraisalStatusService>();
        services.AddScoped<IAssignmentFeeService, AssignmentFeeService>();
        // Single source of truth for the part-built ("current") value — shared by the Decision
        // Summary construction card and the AppraisalForCollateralResult contract, so the screen
        // and the outbound regulatory file cannot drift apart.
        services.AddScoped<IConstructionCurrentValueService, ConstructionCurrentValueService>();

        // Per-Appraisal-Type defaults for the Administration page (Config/assignment-defaults.json).
        services.AddSingleton<IAssignmentDefaultsProvider, FileAssignmentDefaultsProvider>();

        // Register Application Services (pricing)
        services.AddScoped<PricingPropertyDataService>();
        services.AddScoped<PricingReferenceCleanupService>();
        services.AddScoped<ForceSaleRateResolver>();
        services.AddScoped<AppraisalDateResolver>();
        services.AddScoped<AppraisalValuationSummaryService>();

        // Register Domain Services
        // IncomeCalculationService is scoped so it can carry ILogger (injected by DI).
        // PricingCalculationServiceResolver is also scoped because it holds a scoped dependency.
        services.AddScoped<IncomeCalculationService>();
        services.AddScoped<PricingCalculationServiceResolver>();
        // HypothesisCalculationService is stateless; transient is fine.
        services.AddTransient<HypothesisCalculationService>();

        // Register Data Seeders
        services.AddScoped<IDataSeeder<AppraisalDbContext>, AppendixTypeDataSeed>();
        services.AddScoped<IDataSeeder<AppraisalDbContext>, CommitteeThresholdDataSeed>();
        services.AddScoped<IDataSeeder<AppraisalDbContext>, EvaluationCriteriaConfigDataSeed>();

        // Background services
        services.AddHostedService<QuotationAutoCloseService>();

        // Hangfire job: renders + attaches the post-approval Appraisal Summary, then releases the
        // outbound APPRAISAL_COMPLETED webhook. Enqueued by AppraisalSummaryAutoAttachConsumer and by
        // the admin regenerate endpoint.
        services.AddTransient<AppraisalSummaryAutoAttachJob>();

        // Hangfire hourly job: refreshes Appraisals.SLAStatus (see AppraisalRecurringJobs).
        services.AddTransient<AppraisalSlaStatusRefreshJob>();

        // Register supporting data repository
        services.AddScoped<ISupportingDataRepository, SupportingDataRepository>();
        services.AddScoped<IRepository<SupportingData, Guid>, SupportingDataRepository>();

        return services;
    }

    public static IApplicationBuilder UseAppraisalModule(this IApplicationBuilder app)
    {
        app.UseDataSeeding<AppraisalDbContext>();
        app.UseModuleRecurringJobs<AppraisalDbContext>(AppraisalRecurringJobs.All);

        // Read the assignment defaults file now so a bad or missing deploy shows in the startup log.
        _ = app.ApplicationServices.GetRequiredService<IAssignmentDefaultsProvider>().Current;
        return app;
    }
}