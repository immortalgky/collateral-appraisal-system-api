using Shared.Data.Seed;
using Workflow.Data.Seed;
using Workflow.AssigneeSelection.Engine;
using Workflow.AssigneeSelection.Configuration;
using Workflow.AssigneeSelection.Pipeline;
using Workflow.AssigneeSelection.Services;
using Workflow.Meetings.Activities;
using Workflow.Meetings.Domain;
using Workflow.Meetings.Infrastructure;
using Workflow.Workflow.Activities;
using Workflow.Workflow.Activities.Approval;
using Workflow.AssigneeSelection.Teams;
using Workflow.Domain.Committees;
using Workflow.Services.Configuration;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Activities.Factories;
using Workflow.Workflow.Actions.Core;
using Workflow.Workflow.Engine;
using Workflow.Workflow.Engine.Expression;
using Workflow.Workflow.Pipeline;
using Workflow.Workflow.Pipeline.Steps;
using Workflow.Workflow.Services;
using Workflow.Infrastructure;
using Workflow.Sla.Services;
using Workflow.DocumentFollowups.Application;
using Workflow.DocumentFollowups.Infrastructure;
using Workflow.FeeAppointmentApprovals.Application.Policy;
using Workflow.FeeAppointmentApprovals.Infrastructure;
using Workflow.Meetings.Application;
using Workflow.Meetings.Configuration;
using Appraisal.Contracts.Services;
using Workflow.Tasks.Authorization;
using Workflow.Tasks.Services;
using WfIUserGroupService = global::Workflow.Services.Groups.IUserGroupService;
using WfITeamService = global::Workflow.AssigneeSelection.Teams.ITeamService;
using Shared.Scheduling;
using Workflow.Scheduling;

namespace Workflow;

public static class WorkflowModule
{
    public static IServiceCollection AddWorkflowModule(this IServiceCollection services, IConfiguration configuration)
    {
        // Acknowledgement group settings (maps committee code → ack group name)
        services.Configure<AcknowledgementGroupSettings>(
            configuration.GetSection(AcknowledgementGroupSettings.SectionName));

        services.AddScoped<IWorkflowUnitOfWork, WorkflowUnitOfWork>();
        services.AddScoped<IAssignmentRepository, AssignmentRepository>();

        // User group and hashing services
        services.AddScoped<WfIUserGroupService, UserGroupService>();
        services.AddScoped<IGroupHashService, GroupHashService>();
        services.AddScoped<IGroupMonitoringService, GroupMonitoringService>();
        services.AddScoped<ITaskMonitorScope, TaskMonitorScope>();

        // Assignee selector services
        services.AddScoped<ManualAssigneeSelector>();
        services.AddScoped<RoundRobinAssigneeSelector>();
        services.AddScoped<WorkloadBasedAssigneeSelector>();
        services.AddScoped<RandomAssigneeSelector>();
        services.AddScoped<SupervisorAssigneeSelector>();
        services.AddScoped<PreviousOwnerAssigneeSelector>();
        services.AddScoped<StartedByAssigneeSelector>();
        services.AddScoped<PoolAssigneeSelector>();
        services.AddScoped<IAssigneeSelectorFactory, AssigneeSelectorFactory>();
        services.AddScoped<TeamConstrainedAssigneeSelector>();
        services.AddScoped<VariableAssigneeSelector>();
        services.AddScoped<SameAssigneeAsActivitySelector>();
        services.AddScoped<ICascadingAssignmentEngine, CascadingAssignmentEngine>();

        // Team service — queries auth schema (Company = Team, Group = assignment group)
        services.AddScoped<WfITeamService, CompanyTeamService>();

        // Assignment pipeline — 5-stage orchestrator
        services.AddScoped<IAssignmentContextBuilder, AssignmentContextBuilder>();
        services.AddScoped<IAssignmentFilter, TeamFilter>();
        services.AddScoped<IAssignmentFilter, ExclusionFilter>();
        services.AddScoped<IAssignmentValidator, TeamMembershipValidator>();
        services.AddScoped<IAssignmentValidator, ExclusionRuleValidator>();
        services.AddScoped<IAssignmentFinalizer, AssignmentFinalizer>();
        services.AddScoped<IAssignmentPipeline, AssignmentPipeline>();

        // Custom assignment services - extensible assignment logic
        services.AddCustomAssignmentServices()
            .AddService<ClientPreferenceAssignmentService>()
            .AddService<BusinessRulesAssignmentService>()
            .Build();

        // Mock supervisor configuration (remove when UserManagement is implemented)
        services.Configure<MockSupervisorOptions>(configuration.GetSection(MockSupervisorOptions.SectionName));
        services.PostConfigure<MockSupervisorOptions>(options => options.Validate());

        // Workflow services - new clean architecture
        services.AddScoped<IWorkflowDefinitionRepository, WorkflowDefinitionRepository>();
        services.AddScoped<IWorkflowInstanceRepository, WorkflowInstanceRepository>();
        services.AddScoped<IWorkflowActivityExecutionRepository, WorkflowActivityExecutionRepository>();
        services.AddScoped<IWorkflowActivityFactory, WorkflowActivityFactory>();

        // Version repository
        services.AddScoped<IWorkflowDefinitionVersionRepository, WorkflowDefinitionVersionRepository>();

        // Versioning: schema diff + instance impact analysis
        services.AddScoped<global::Workflow.Workflow.Versioning.SchemaDiffing.IWorkflowSchemaDiffer,
            global::Workflow.Workflow.Versioning.SchemaDiffing.WorkflowSchemaDiffer>();
        services.AddScoped<global::Workflow.Workflow.Versioning.IInstanceImpactAnalyzer,
            global::Workflow.Workflow.Versioning.InstanceImpactAnalyzer>();
        services.AddScoped<global::Workflow.Workflow.Versioning.IActivityNameLock,
            global::Workflow.Workflow.Versioning.ActivityNameLock>();
        services.AddScoped<global::Workflow.Workflow.Versioning.IInstanceImpactReader,
            global::Workflow.Workflow.Versioning.InstanceImpactReader>();

        // Additional repositories
        services.AddScoped<IWorkflowOutboxRepository, WorkflowOutboxRepository>();
        services.AddScoped<IWorkflowBookmarkRepository, WorkflowBookmarkRepository>();
        services.AddScoped<IWorkflowExecutionLogRepository, WorkflowExecutionLogRepository>();

        // Bookmark and fault handling services
        services.AddScoped<IWorkflowBookmarkService, WorkflowBookmarkService>();
        services.AddScoped<IWorkflowFaultHandler, WorkflowFaultHandler>();

        // NEW ARCHITECTURE: Specialized service components
        services.AddScoped<IFlowControlManager, FlowControlManager>();
        services.AddScoped<IWorkflowLifecycleManager, WorkflowLifecycleManager>();
        services.AddScoped<IWorkflowPersistenceService, WorkflowPersistenceService>();
        services.AddScoped<IWorkflowEventPublisher, WorkflowEventPublisher>();
        services.AddScoped<IWorkflowStateManager, WorkflowStateManager>();

        // Core execution engine - orchestration responsibilities
        services.AddScoped<IWorkflowEngine, WorkflowEngine>();

        // Engine extension points (registration order = run order; the two implementations do not interact)
        services.AddScoped<IResumeInputHook, ApprovalTierInputHook>();
        services.AddScoped<INextActivityRedirector, MeetingRedirector>();

        // Service layer - thin coordination layer 
        services.AddScoped<IWorkflowService, WorkflowService>();

        services.AddScoped<IWorkflowSignalDispatcher, WorkflowSignalDispatcher>();

        services.AddScoped<IWorkflowNotificationService, WorkflowNotificationService>();
        services.AddScoped<IWorkflowAuditService, WorkflowAuditService>();
        services.AddScoped<IWorkflowResilienceService, WorkflowResilienceService>();
        services.AddScoped<ITaskConfigurationService, TaskConfigurationService>();
        services.AddScoped<ISegregationOfDutiesGuard, SegregationOfDutiesGuard>();
        services.AddScoped<ICompanyRoundRobinConfigService, CompanyRoundRobinConfigService>();
        services.AddScoped<IAutoAssignmentRuleService, AutoAssignmentRuleService>();

        // Workflow expression evaluator and action executor
        services.AddScoped<IExpressionEvaluator, ExpressionEvaluator>();
        services.AddScoped<IWorkflowExpressionEvaluator, WorkflowExpressionEvaluator>();
        services.AddScoped<IWorkflowActionExecutor, WorkflowActionExecutor>();

        // Workflow activities
        services.AddScoped<TaskActivity>();
        services.AddScoped<RoutingActivity>();
        services.AddScoped<CompanySelectionActivity>();
        services.AddScoped<InternalFollowupSelectionActivity>();
        services.AddScoped<ApprovalActivity>();
        services.AddScoped<MeetingActivity>();
        services.AddScoped<AwaitSignalActivity>();
        services.AddScoped<SwitchActivity>();
        services.AddScoped<IfElseActivity>();
        services.AddScoped<ForkActivity>();
        services.AddScoped<JoinActivity>();
        services.AddScoped<StartActivity>();
        services.AddScoped<EndActivity>();
        services.AddScoped<FanOutTaskActivity>();

        // Meeting infrastructure
        services.AddScoped<IMeetingRepository, MeetingRepository>();
        services.AddScoped<IMeetingNoGenerator, MeetingNoGenerator>();
        services.AddScoped<IMeetingConfigurationRepository, MeetingConfigurationRepository>();
        services.AddScoped<IMeetingDocumentGenerator, MeetingDocumentGenerator>();

        // Approval infrastructure
        services.AddScoped<IApprovalMemberResolver, ApprovalMemberResolver>();
        services.AddScoped<IApprovalVoteRepository, ApprovalVoteRepository>();
        services.AddScoped<ICommitteeRepository, CommitteeRepository>();
        services.AddScoped<IUserDirectory, UserDirectory>();

        // Company routing
        services.AddScoped<ICompanyRoundRobinService, CompanyRoundRobinService>();

        // Internal staff followup routing
        services.AddScoped<IInternalStaffRoundRobinService, InternalStaffRoundRobinService>();

        // Cross-module relay: allows other modules (e.g. Appraisal) to forward admin input
        // into an open workflow task without a direct reference to the Workflow engine.
        services.AddScoped<IWorkflowRelayService, WorkflowRelayService>();

        // SLA services
        services.AddScoped<Contracts.Sla.IBusinessTimeCalculator, BusinessTimeCalculator>();
        services.AddScoped<ISlaCalculator, SlaCalculator>();
        services.AddScoped<ISlaCalculatorClient, SlaCalculatorClient>();
        services.AddHostedService<SlaMonitorService>();

        // Task lock expiry — releases stale pool task locks every 5 minutes
        services.AddHostedService<TaskLockExpiryService>();

        // Quotation two-person rule: task ownership service (Appraisal contract, Workflow impl)
        services.AddScoped<IQuotationTaskOwnershipService, QuotationTaskOwnershipService>();

        // Cross-module adapters: expose Workflow pool-task helpers under Appraisal.Contracts interfaces
        // so GetQuotationsQueryHandler can build pool-task visibility clauses without a Workflow project ref.
        services.AddScoped<Appraisal.Contracts.Services.IUserGroupService, Tasks.Services.UserGroupServiceAdapter>();
        services.AddScoped<Appraisal.Contracts.Services.ITeamService, Tasks.Services.TeamServiceAdapter>();
        services.AddScoped<Appraisal.Contracts.Services.IPoolTaskClauseService, Tasks.Services.PoolTaskClauseService>();

        // Activity process pipeline (pluggable pipeline v2)
        // (UpdateAssignmentStatusStep removed — assignment status is event-driven via the
        //  WorkflowTransitioned consumer in the Appraisal module.)
        services.AddScoped<IActivityProcessStep, ValidateHasAppraisedValueStep>();
        services.AddScoped<IActivityProcessStep, ValidateTaskOwnershipStep>();
        services.AddScoped<IActivityProcessStep, ValidateDecisionConstraintsStep>();
        services.AddScoped<IActivityProcessStep, EmitAppraisalCreationRequestedStep>();
        services.AddScoped<IActivityProcessStep, SetVariableStep>();
        services.AddScoped<IActivityProcessStep, RequireDocumentFollowupClearedStep>();
        services.AddScoped<IActivityProcessStep, RequireNoActiveQuotationStep>();
        services.AddScoped<IActivityProcessStep, ValidateAppraisalFieldsStep>();
        services.AddScoped<IActivityProcessStep, ValidatePropertyMandatoryFieldsStep>();
        services.AddSingleton<IStepCatalog>(sp =>
        {
            // Build catalog from a transient scope so we get one instance of each step for descriptor reading
            using var scope = sp.CreateScope();
            var steps = scope.ServiceProvider.GetRequiredService<IEnumerable<IActivityProcessStep>>();
            return new StepCatalog(steps);
        });
        services.AddSingleton<IPredicateEvaluator, JintPredicateEvaluator>();
        services.AddScoped<IActivityProcessExecutionSink, ActivityProcessExecutionSink>();
        // SignalR-backed progress reporter pushes per-step events to user-{userId} group.
        // NoOpActivityProgressReporter is available for callers without a live Hub context.
        services.AddScoped<IActivityProgressReporter, SignalRActivityProgressReporter>();
        services.AddScoped<IActivityProcessPipeline, ActivityProcessPipeline>();
        services.AddScoped<AppraisalCreationTriggerEvaluator>();

        // Document followup services
        services.AddScoped<IDocumentFollowupGate, DocumentFollowupGate>();

        // Fee appointment approval services
        services.AddScoped<IFeeAppointmentApprovalPolicyService, FeeAppointmentApprovalPolicyService>();

        // Data seeders
        services.AddScoped<IDataSeeder<WorkflowDbContext>, Data.Seed.ActivityProcessConfigurationSeeder>();
        services.AddScoped<IDataSeeder<WorkflowDbContext>, Data.Seed.CommitteeDataSeed>();
        // Workflow definitions first: AppraisalSlaPolicySeeder below looks the appraisal definition up
        // by name and skips silently when it is missing, and seeders run in registration order.
        services.AddScoped<IDataSeeder<WorkflowDbContext>, Workflow.Infrastructure.Seed.AppraisalWorkflowDefinitionSeeder>();
        services.AddScoped<IDataSeeder<WorkflowDbContext>, DocumentFollowupWorkflowDefinitionSeeder>();
        services.AddScoped<IDataSeeder<WorkflowDbContext>, Workflow.Infrastructure.Seed.QuotationWorkflowDefinitionSeeder>();
        services.AddScoped<IDataSeeder<WorkflowDbContext>, Sla.Infrastructure.Seed.BusinessHoursConfigSeeder>();
        services.AddScoped<IDataSeeder<WorkflowDbContext>, Sla.Infrastructure.Seed.AppraisalSlaPolicySeeder>();
        services.AddScoped<IDataSeeder<WorkflowDbContext>, FeeAppointmentApprovalWorkflowDefinitionSeeder>();
        services.AddScoped<IDataSeeder<WorkflowDbContext>, FeeApprovalDefaultConfigSeeder>();
        services.AddScoped<IDataSeeder<WorkflowDbContext>, Services.Configuration.TaskAssignmentConfigSeeder>();
        services.AddScoped<IDataSeeder<WorkflowDbContext>, Services.Configuration.AutoAssignmentRuleSeeder>();
        services.AddScoped<IDataSeeder<WorkflowDbContext>, AssigneeSelection.Seed.CompanyRoundRobinConfigSeeder>();

        // Workflow DbContext with its own migration assembly and history table
        services.AddDbContext<WorkflowDbContext>((sp, options) =>
        {
            options.AddInterceptors(sp.GetServices<ISaveChangesInterceptor>());
            options.UseSqlServer(configuration.GetConnectionString("Database"), sqlOptions =>
            {
                sqlOptions.EnableRetryOnFailure();
                sqlOptions.MigrationsAssembly(typeof(WorkflowDbContext).Assembly.GetName()
                    .Name); // Workflow assembly
                sqlOptions.MigrationsHistoryTable("__EFMigrationsHistory", "workflow");
            });
        });

        return services;
    }

    public static IApplicationBuilder UseWorkflowModule(this IApplicationBuilder app)
    {
        app.UseDataSeeding<WorkflowDbContext>();
        // Read-only: seeding is off outside Development, so nothing else would notice if the
        // activity-pipeline rows were never applied to this database.
        app.UseActivityProcessAssertion();
        app.UseModuleRecurringJobs<WorkflowDbContext>(WorkflowRecurringJobs.All);

        return app;
    }
}