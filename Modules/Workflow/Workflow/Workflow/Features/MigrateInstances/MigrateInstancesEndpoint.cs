using Carter;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Shared.Exceptions;
using Shared.Identity;
using Workflow.Data;
using Workflow.Workflow.Models;
using Workflow.Workflow.Repositories;
using Workflow.Workflow.Services;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Versioning;
using Workflow.Workflow.Versioning.SchemaDiffing;

namespace Workflow.Workflow.Features.MigrateInstances;

public class MigrateInstancesEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/workflows/definitions/{definitionId:guid}/versions/{targetVersionId:guid}/migrate", async (
                Guid definitionId,
                Guid targetVersionId,
                MigrateInstancesRequest request,
                ISender sender,
                ICurrentUserService currentUser,
                CancellationToken cancellationToken) =>
            {
                var command = new MigrateInstancesCommand(
                    definitionId,
                    targetVersionId,
                    request.SafeInstanceIds ?? Array.Empty<Guid>(),
                    request.ManualRemaps ?? new Dictionary<Guid, string>(),
                    currentUser.UserCode ?? "system");

                var result = await sender.Send(command, cancellationToken);
                return Results.Ok(result);
            })
            .RequireAuthorization(WorkflowBuilderPolicy.Manage)
            .WithName("MigrateInstances")
            .WithTags("Workflows");
    }
}

public record MigrateInstancesRequest(
    Guid[]? SafeInstanceIds,
    Dictionary<Guid, string>? ManualRemaps);

/// <param name="MigratedBy">Actor from the token, never from the body.</param>
public record MigrateInstancesCommand(
    Guid DefinitionId,
    Guid TargetVersionId,
    Guid[] SafeInstanceIds,
    Dictionary<Guid, string> ManualRemaps,
    string MigratedBy) : IRequest<MigrateInstancesResponse>;

/// <param name="Skipped">True when nothing had to change (already on the target version); not counted as failed.</param>
public record MigrateInstanceResult(
    Guid InstanceId,
    bool Success,
    string? Error,
    string? NewCurrentActivityId,
    bool Skipped = false);

/// <remarks>
/// Request-level problems (unknown target, target not Published, schema unreadable) are thrown as
/// 404/409 ProblemDetails. Each batch of instances is one DB transaction; one that loses an optimistic-concurrency
/// race fails as a unit while the others commit. An instance keeps its activity: only the version pin moves, and
/// only after the server re-checks type, effective name and impact. <c>manualRemaps</c> survives in the contract but
/// accepts only the instance's own activity id.
/// </remarks>
public record MigrateInstancesResponse(
    int MigratedCount,
    int FailedCount,
    int SkippedCount,
    IReadOnlyList<MigrateInstanceResult> Results,
    string MigratedBy);

public class MigrateInstancesCommandHandler
    : IRequestHandler<MigrateInstancesCommand, MigrateInstancesResponse>
{
    private const int BatchSize = 100;

    private readonly IWorkflowDefinitionVersionRepository _versionRepository;
    private readonly IWorkflowInstanceRepository _instanceRepository;
    private readonly IWorkflowPersistenceService _persistenceService;
    private readonly IInstanceImpactAnalyzer _analyzer;
    private readonly IWorkflowSchemaDiffer _differ;
    private readonly WorkflowDbContext _dbContext;
    private readonly ILogger<MigrateInstancesCommandHandler> _logger;

    public MigrateInstancesCommandHandler(
        IWorkflowDefinitionVersionRepository versionRepository,
        IWorkflowInstanceRepository instanceRepository,
        IWorkflowPersistenceService persistenceService,
        IInstanceImpactAnalyzer analyzer,
        IWorkflowSchemaDiffer differ,
        WorkflowDbContext dbContext,
        ILogger<MigrateInstancesCommandHandler> logger)
    {
        _versionRepository = versionRepository;
        _instanceRepository = instanceRepository;
        _persistenceService = persistenceService;
        _analyzer = analyzer;
        _differ = differ;
        _dbContext = dbContext;
        _logger = logger;
    }

    public async Task<MigrateInstancesResponse> Handle(
        MigrateInstancesCommand request, CancellationToken cancellationToken)
    {
        var results = new List<MigrateInstanceResult>();

        var targetVersion = await _versionRepository.GetByIdAsync(request.TargetVersionId, cancellationToken);
        if (targetVersion is null || targetVersion.DefinitionId != request.DefinitionId)
            throw new NotFoundException("Target version not found for this definition");

        // Only the live version may receive instances: a Draft can still change under them and a
        // Deprecated one is on its way out.
        if (targetVersion.Status != VersionStatus.Published)
            throw new ConflictException(
                $"Target version {targetVersion.Version} must be Published to receive instances (status={targetVersion.Status})");

        var targetSchema = await _persistenceService.GetSchemaByVersionIdAsync(targetVersion.Id, cancellationToken)
                           ?? throw new ConflictException("Target schema could not be loaded");

        var targetActivityIds = targetSchema.Activities.ToDictionary(a => a.Id);

        // Collect ids up-front and validate no overlap.
        var safeIds = request.SafeInstanceIds.ToHashSet();
        foreach (var remapId in request.ManualRemaps.Keys)
        {
            if (safeIds.Contains(remapId))
            {
                results.Add(new MigrateInstanceResult(remapId, false,
                    "Instance appears in both SafeInstanceIds and ManualRemaps", null));
            }
        }

        var allInstanceIds = safeIds
            .Union(request.ManualRemaps.Keys)
            .Except(results.Where(r => !r.Success).Select(r => r.InstanceId))
            .ToList();

        var migrated = 0;
        var skipped = 0;
        var failed = results.Count;
        // Old schemas by version id, for the task-name rename rule; instances usually share one source version.
        var sourceSchemas = new Dictionary<Guid, WorkflowSchema?>();
        // Server-side re-check of "Safe": same analyzer as preview/list, once per (source version, activity).
        var changesBySource = new Dictionary<Guid, IReadOnlyList<global::Workflow.Workflow.Models.BreakingChange>>();
        var classified = new Dictionary<(Guid, string), InstanceImpactClassification>();
        InstanceImpactClassification ClassifyForTarget(WorkflowSchema source, WorkflowInstance instance)
        {
            var key = (instance.WorkflowDefinitionVersionId, instance.CurrentActivityId);
            if (classified.TryGetValue(key, out var cached)) return cached;
            if (!changesBySource.TryGetValue(key.Item1, out var changes))
                changesBySource[key.Item1] = changes = _differ.Diff(source, targetSchema);
            return classified[key] = _analyzer.ClassifyActivities([key.Item2], source, changes)[key.Item2];
        }

        async Task<WorkflowSchema?> SourceSchemaAsync(Guid versionId)
        {
            if (!sourceSchemas.TryGetValue(versionId, out var schema))
                sourceSchemas[versionId] = schema = await _persistenceService.GetSchemaByVersionIdAsync(versionId, cancellationToken);
            return schema;
        }

        // One instance: validate, then move it. Adds exactly one entry to `results`.
        async Task ProcessInstanceAsync(Guid instanceId, List<(Guid Id, Guid FromVersion, string FromActivity, string ToActivity)> movedLog,
            List<Guid> movedIds, CancellationToken ct)
        {
            var instance = await _instanceRepository.GetByIdAsync(instanceId, ct);
            if (instance is null)
            {
                results.Add(new MigrateInstanceResult(instanceId, false, "Instance not found", null));
                failed++;
                return;
            }

            if (instance.WorkflowDefinitionId != request.DefinitionId)
            {
                results.Add(new MigrateInstanceResult(instanceId, false, "Instance belongs to a different workflow definition", null));
                failed++;
                return;
            }

            if (instance.Status is not (WorkflowStatus.Running or WorkflowStatus.Suspended))
            {
                results.Add(new MigrateInstanceResult(instanceId, false,
                    $"Instance is not in flight (status={instance.Status})", null));
                failed++;
                return;
            }

            if (instance.WorkflowDefinitionVersionId == request.TargetVersionId)
            {
                results.Add(new MigrateInstanceResult(instanceId, false,
                    "Instance is already on the target version", instance.CurrentActivityId, Skipped: true));
                skipped++;
                return;
            }

        // The open branch tasks live in several activities at once; only CurrentActivityId is checked below, so the
        // others could not be verified against the target version.
        if (instance.IsInParallelMode())
        {
            results.Add(new MigrateInstanceResult(instanceId, false,
                "Instance is inside a parallel Fork/Join section; pin the instance instead", null));
            failed++;
            return;
        }

        // Activity identity is fixed once published: code and configuration key on the id, so a manual remap to
        // another activity is not supported. A remap to the instance's own id is just "migrate this one", and
        // goes through exactly the same checks as a safe one.
        if (request.ManualRemaps.TryGetValue(instanceId, out var remapTarget) && remapTarget != instance.CurrentActivityId)
        {
            results.Add(new MigrateInstanceResult(instanceId, false,
                "Remapping to another activity is not supported; pin the instance instead", null));
            failed++;
            return;
        }

        if (!targetActivityIds.TryGetValue(instance.CurrentActivityId ?? string.Empty, out var landingActivity))
        {
            // "Safe" was decided by the preview; the schema may have changed since, or the caller never
            // previewed. Moving the version while the activity id has no home in the target would strand the instance.
            results.Add(new MigrateInstanceResult(instanceId, false,
                $"Current activity '{instance.CurrentActivityId}' does not exist in the target version; remapping to another activity is not supported, pin the instance instead",
                null));
            failed++;
            return;
        }

        // The open task / execution rows belong to the SOURCE activity's kind, so the target must be the same kind.
        var sourceSchema = await SourceSchemaAsync(instance.WorkflowDefinitionVersionId);
        var sourceActivity = sourceSchema?.Activities.FirstOrDefault(a => a.Id == instance.CurrentActivityId);
        string? refusal = null;
        if (sourceSchema is null)
            refusal = $"Source version {instance.WorkflowDefinitionVersionId} is missing or unreadable";
        else if (sourceActivity is null)
            refusal = $"Cannot verify the move: activity '{instance.CurrentActivityId}' was not found in the instance's current version";
        else if (sourceActivity.Type != landingActivity.Type)
            refusal = $"'{landingActivity.Id}' has type {landingActivity.Type} but the instance waits at an activity of type {sourceActivity.Type}; the type must match";
        else if (ActivityNameLock.EffectiveName(sourceActivity) != ActivityNameLock.EffectiveName(landingActivity))
            refusal = $"The activity's name changed ('{ActivityNameLock.EffectiveName(sourceActivity)}' -> '{ActivityNameLock.EffectiveName(landingActivity)}'); " +
                      "the open task is named after it and would no longer match, so the instance cannot move";
        else if (ClassifyForTarget(sourceSchema, instance) == InstanceImpactClassification.Unsafe)
            refusal = $"Moving the instance from '{instance.CurrentActivityId}' is Unsafe for the target version (it sits on or can reach a breaking change); pin the instance instead";

        if (refusal is not null)
        {
            results.Add(new MigrateInstanceResult(instanceId, false, refusal, null));
            failed++;
            return;
        }

        // No try/catch around the move: if anything throws, the batch rolls back, so an instance can never be
        // half-saved while reported as failed.
        var previousActivityId = instance.CurrentActivityId;
        var previousVersionId = instance.WorkflowDefinitionVersionId;
        instance.MigrateToVersion(request.TargetVersionId, remappedCurrentActivityId: null);
        await _instanceRepository.UpdateAsync(instance, ct);

            movedIds.Add(instance.Id);
            movedLog.Add((instance.Id, previousVersionId, previousActivityId, instance.CurrentActivityId));
            results.Add(new MigrateInstanceResult(instanceId, true, null, instance.CurrentActivityId));
            migrated++;
        }

        // Process in batches of BatchSize — each batch = one transaction.
        for (var offset = 0; offset < allInstanceIds.Count; offset += BatchSize)
        {
            var batchIds = allInstanceIds.Skip(offset).Take(BatchSize).ToList();
            var resultsBefore = results.Count;
            var (migratedBefore, failedBefore, skippedBefore) = (migrated, failed, skipped);
            var movedIds = new List<Guid>();
            var movedLog = new List<(Guid Id, Guid FromVersion, string FromActivity, string ToActivity)>();

            try
            {
                // SqlServer retry-on-failure forbids a user transaction outside an execution strategy. The strategy
                // may re-run the whole batch, so each attempt starts from a clean slate; and if a connection drop
                // hides a commit that actually landed, verifySucceeded finds the moved instances and stops the
                // retry (which would otherwise report them as "already on the target version").
                await _dbContext.Database.CreateExecutionStrategy().ExecuteAsync<object?, bool>(
                    null,
                    async (_, _, ct) =>
                    {
                        results.RemoveRange(resultsBefore, results.Count - resultsBefore);
                        (migrated, failed, skipped) = (migratedBefore, failedBefore, skippedBefore);
                        movedIds.Clear();
                        movedLog.Clear();
                        _dbContext.ChangeTracker.Clear();
                        await using var tx = await _dbContext.Database.BeginTransactionAsync(ct);

                        foreach (var instanceId in batchIds)
                            await ProcessInstanceAsync(instanceId, movedLog, movedIds, ct);

                        await _instanceRepository.SaveChangesAsync(ct);
                        await tx.CommitAsync(ct);
                        return true;
                    },
                    async (context, _, ct) =>
                    {
                        if (movedIds.Count == 0) return new Microsoft.EntityFrameworkCore.Storage.ExecutionResult<bool>(false, false);
                        var ids = movedIds.ToList();
                        var landed = await context.Set<WorkflowInstance>().AsNoTracking()
                            .CountAsync(i => ids.Contains(i.Id) && i.WorkflowDefinitionVersionId == request.TargetVersionId, ct);
                        return landed == ids.Count ? new Microsoft.EntityFrameworkCore.Storage.ExecutionResult<bool>(true, true) : new Microsoft.EntityFrameworkCore.Storage.ExecutionResult<bool>(false, false);
                    },
                    cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // The batch's transaction was rolled back; keep the committed batches and fail this one.
                for (var i = resultsBefore; i < results.Count; i++)
                    if (results[i].Success)
                        results[i] = results[i] with { Success = false, Error = "Instance changed concurrently; retry", NewCurrentActivityId = null };
                migrated = migratedBefore;
                failed = failedBefore + results.Skip(resultsBefore).Count(r => !r.Success && !r.Skipped);
                skipped = skippedBefore + results.Skip(resultsBefore).Count(r => r.Skipped);
                _dbContext.ChangeTracker.Clear();
                continue;
            }

            // Logged only now that the commit is known to have landed.
            foreach (var (id, fromVersion, fromActivity, toActivity) in movedLog)
                _logger.LogInformation(
                    "WORKFLOW MIGRATION: instance {InstanceId} moved from version {FromVersionId} to {ToVersionId} ({FromActivity} -> {ToActivity}) by {MigratedBy}",
                    id, fromVersion, request.TargetVersionId, fromActivity, toActivity, request.MigratedBy);
        }

        return new MigrateInstancesResponse(migrated, failed, skipped, results, request.MigratedBy);
    }
}
