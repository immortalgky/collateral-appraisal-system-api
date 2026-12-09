using Workflow.Workflow.Activities.Approval;
using Workflow.Workflow.Activities.Core;
using Workflow.Workflow.Activities.Factories;
using Workflow.Workflow.Engine;
using Workflow.Workflow.Models;
using Workflow.Workflow.Schema;
using Workflow.Workflow.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shared.Exceptions;
using Shared.Time;
using Workflow.Workflow.Engine.Core;
using Xunit;

namespace Workflow.Tests.Workflow.Engine;

/// <summary>
/// Comprehensive unit tests for WorkflowEngine covering all orchestration methods
/// Tests activity execution, workflow coordination, flow control, and lifecycle management
/// </summary>
public class WorkflowEngineTests
{
    private readonly IWorkflowActivityFactory _activityFactory;
    private readonly IFlowControlManager _flowControlManager;
    private readonly IWorkflowLifecycleManager _lifecycleManager;
    private readonly IWorkflowPersistenceService _persistenceService;
    private readonly IWorkflowStateManager _stateManager;
    private readonly global::Workflow.Workflow.Repositories.IWorkflowDefinitionVersionRepository _versionRepository;
    private readonly ILogger<WorkflowEngine> _logger;
    private readonly WorkflowEngine _workflowEngine;
    private readonly IWorkflowActivity _mockActivity;

    public WorkflowEngineTests()
    {
        _activityFactory = Substitute.For<IWorkflowActivityFactory>();
        _flowControlManager = Substitute.For<IFlowControlManager>();
        _lifecycleManager = Substitute.For<IWorkflowLifecycleManager>();
        _persistenceService = Substitute.For<IWorkflowPersistenceService>();
        _stateManager = Substitute.For<IWorkflowStateManager>();
        _versionRepository =
            Substitute.For<global::Workflow.Workflow.Repositories.IWorkflowDefinitionVersionRepository>();
        _logger = Substitute.For<ILogger<WorkflowEngine>>();

        // Default: any GetCurrentPublishedAsync returns a fresh Draft-then-Published version wrapper;
        // tests that need missing-definition semantics override this call.
        _versionRepository
            .GetCurrentPublishedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var definitionId = ci.Arg<Guid>();
                return Task.FromResult<global::Workflow.Workflow.Models.WorkflowDefinitionVersion?>(
                    global::Workflow.Workflow.Models.WorkflowDefinitionVersion.Create(
                        definitionId, 1, "t", "t", "{}", "c", "tester"));
            });


        _mockActivity = Substitute.For<IWorkflowActivity>();

        // Default mock: variable updates succeed
        _stateManager.UpdateWorkflowVariablesAsync(
                Arg.Any<WorkflowInstance>(), Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(StateUpdateResult.Success());

        var dateTimeProvider = Substitute.For<IDateTimeProvider>();
        dateTimeProvider.ApplicationNow.Returns(new DateTime(2026, 4, 19, 12, 0, 0));
        dateTimeProvider.Now.Returns(new DateTime(2026, 4, 19, 12, 0, 0));

        _workflowEngine = new WorkflowEngine(
            _activityFactory,
            _flowControlManager,
            _lifecycleManager,
            _persistenceService,
            _stateManager,
            _versionRepository,
            dateTimeProvider,
            // The application hooks run for real, so the meeting-redirect tests below still go through them.
            [new ApprovalTierInputHook(_stateManager, dateTimeProvider)],
            [new global::Workflow.Meetings.Infrastructure.MeetingRedirector(
                _persistenceService,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<global::Workflow.Meetings.Infrastructure.MeetingRedirector>.Instance)],
            _logger);
        _dateTimeProvider = dateTimeProvider;
    }

    private readonly IDateTimeProvider _dateTimeProvider;

    private sealed class RecordingHook : IResumeInputHook
    {
        public ResumeContext? Seen { get; private set; }
        public Dictionary<string, object>? Received { get; private set; }
        public Dictionary<string, object>? Returned { get; private set; }

        public Task<Dictionary<string, object>> BeforeActivityAsync(
            ResumeContext context, Dictionary<string, object> input, CancellationToken cancellationToken)
        {
            Seen = context;
            Received = input;
            Returned = new Dictionary<string, object>(input) { ["staged-by-hook"] = true };
            return Task.FromResult(Returned);
        }
    }

    private sealed class DetourRedirector(string from, string to) : INextActivityRedirector
    {
        public string? SawCurrent { get; private set; }

        public Task<ActivityDefinition> RedirectAsync(
            global::Workflow.Workflow.Engine.Core.WorkflowExecutionContext context, string currentActivityId,
            ActivityDefinition next, CancellationToken cancellationToken)
        {
            SawCurrent = currentActivityId;
            return Task.FromResult(next.Id == from ? context.Schema.Activities.Single(a => a.Id == to) : next);
        }
    }

    private (Guid Id, WorkflowInstance Instance, string ActivityId) ArrangeResumable()
    {
        var id = Guid.NewGuid();
        var activityId = "test-activity";
        var instance = CreateTestWorkflowInstance();
        instance.SetCurrentActivity(activityId, "user@company.com");
        instance.UpdateStatus(WorkflowStatus.Suspended, "Waiting");
        var schema = CreateTestWorkflowSchema();
        // Under the new contract "no next activity" only completes the workflow when the activity has no
        // outgoing transitions; an unmatched decision with edges present is a 409. Keep the schema consistent.
        schema.Transitions.RemoveAll(t => t.From == activityId);
        _persistenceService.GetWorkflowInstanceAsync(id, Arg.Any<CancellationToken>()).Returns(instance);
        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(schema);
        _stateManager.ValidateWorkflowState(instance, activityId, WorkflowStatus.Suspended)
            .Returns(new StateValidationResult { IsValid = true });
        _activityFactory.CreateActivity(Arg.Any<string>()).Returns(_mockActivity);
        _flowControlManager.DetermineNextActivityAsync(
                schema, activityId, Arg.Any<ActivityResult>(), Arg.Any<Dictionary<string, object>>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));
        return (id, instance, activityId);
    }

    [Fact]
    public async Task ResumeWorkflowAsync_AnActivityThrowingBadRequest_StillTakesTheFailedPath()
    {
        var (id, _, activityId) = ArrangeResumable();
        _mockActivity.ResumeAsync(Arg.Any<ActivityContext>(), Arg.Any<Dictionary<string, object>>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new Shared.Exceptions.BadRequestException("from the activity"));

        // Only a hook's rejection is a 400; an activity's is an ordinary activity failure.
        var result = await _workflowEngine.ResumeWorkflowAsync(
            id, activityId, "user@company.com", new Dictionary<string, object> { ["decision"] = "approved" });

        result.Status.Should().Be(WorkflowExecutionStatus.Failed);
    }

    [Fact]
    public async Task ResumeWorkflowAsync_WhenNoHookChangesTheInput_StagedInputStaysNull()
    {
        var (id, _, activityId) = ArrangeResumable();
        _mockActivity.ResumeAsync(Arg.Any<ActivityContext>(), Arg.Any<Dictionary<string, object>>(),
                Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object>()));

        var result = await _workflowEngine.ResumeWorkflowAsync(
            id, activityId, "user@company.com", new Dictionary<string, object> { ["decision"] = "approved" });

        result.Status.Should().Be(WorkflowExecutionStatus.Completed);
        result.StagedInput.Should().BeNull("the service then publishes the caller's own input, as before hooks existed");
    }

    [Fact]
    public async Task ResumeWorkflowAsync_RunsTheRegisteredHookAndRedirector()
    {
        // Arrange: a hook that stages the input, and a redirector that sends "end" to "detour".
        var hook = new RecordingHook();
        var redirector = new DetourRedirector(from: "end", to: "detour");
        var engine = new WorkflowEngine(
            _activityFactory, _flowControlManager, _lifecycleManager, _persistenceService, _stateManager,
            _versionRepository, _dateTimeProvider, [hook], [redirector], _logger);

        var workflowInstanceId = Guid.NewGuid();
        var activityId = "test-activity";
        var input = new Dictionary<string, object> { ["decision"] = "approved" };
        var instance = CreateTestWorkflowInstance();
        instance.SetCurrentActivity(activityId, "user@company.com");
        instance.UpdateStatus(WorkflowStatus.Suspended, "Waiting");
        var schema = CreateTestWorkflowSchema();
        schema.Activities.Add(CreateTestActivityDefinition("detour", "EndActivity"));

        _persistenceService.GetWorkflowInstanceAsync(workflowInstanceId, Arg.Any<CancellationToken>())
            .Returns(instance);
        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(schema);
        _stateManager.ValidateWorkflowState(instance, activityId, WorkflowStatus.Suspended)
            .Returns(new StateValidationResult { IsValid = true });
        _activityFactory.CreateActivity(Arg.Any<string>()).Returns(_mockActivity);
        _mockActivity.ResumeAsync(Arg.Any<ActivityContext>(), Arg.Any<Dictionary<string, object>>(),
                Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object>()));
        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object>()));
        _flowControlManager.DetermineNextActivityAsync(
                schema, activityId, Arg.Any<ActivityResult>(), Arg.Any<Dictionary<string, object>>(),
                Arg.Any<CancellationToken>())
            .Returns("end");
        _flowControlManager.DetermineNextActivityAsync(
                schema, "detour", Arg.Any<ActivityResult>(), Arg.Any<Dictionary<string, object>>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));

        // Act
        var result = await engine.ResumeWorkflowAsync(workflowInstanceId, activityId, "user@company.com", input);

        // Assert: the hook saw the resume context and its result is what the activity and the result carry.
        hook.Seen!.CurrentActivity.Id.Should().Be(activityId);
        hook.Seen.Instance.Should().BeSameAs(instance);
        hook.Seen.CompletedBy.Should().Be("user@company.com");
        hook.Received.Should().BeSameAs(input);
        result.StagedInput.Should().BeSameAs(hook.Returned);
        await _mockActivity.Received(1).ResumeAsync(
            Arg.Any<ActivityContext>(), Arg.Is<Dictionary<string, object>>(d => ReferenceEquals(d, hook.Returned)),
            Arg.Any<CancellationToken>());

        // ...and the redirector's choice is the step the workflow advances to.
        redirector.SawCurrent.Should().Be(activityId);
        await _lifecycleManager.Received(1).AdvanceWorkflowAsync(
            instance, "detour", completedBy: "user@company.com", cancellationToken: Arg.Any<CancellationToken>());
        await _lifecycleManager.DidNotReceive().AdvanceWorkflowAsync(
            instance, "end", completedBy: "user@company.com", cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Constructor_WithValidDependencies_ShouldCreateInstance()
    {
        // Act & Assert
        _workflowEngine.Should().NotBeNull();
    }

    [Fact]
    public async Task ExecuteActivityAsync_WithValidActivity_ShouldExecuteAndReturnResult()
    {
        // Arrange
        var activityDefinition = CreateTestActivityDefinition("test-activity", "TaskActivity");
        var context = CreateTestActivityContext();
        var expectedResult = ActivityResult.Success(new Dictionary<string, object> { ["completed"] = true });

        _activityFactory.CreateActivity("TaskActivity").Returns(_mockActivity);
        _mockActivity.ExecuteAsync(context, Arg.Any<CancellationToken>()).Returns(expectedResult);

        // Act
        var result =
            await _workflowEngine.ExecuteActivityAsync(activityDefinition, context,
                TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ActivityResultStatus.Completed);
        result.OutputData.Should().ContainKey("completed");
        result.OutputData["completed"].Should().Be(true);

        // Verify activity factory was called
        _activityFactory.Received(1).CreateActivity("TaskActivity");
        await _mockActivity.Received(1).ExecuteAsync(context, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteActivityAsync_WithActivityException_ShouldReturnFailedResult()
    {
        // Arrange
        var activityDefinition = CreateTestActivityDefinition("test-activity", "TaskActivity");
        var context = CreateTestActivityContext();

        _activityFactory.CreateActivity("TaskActivity").Returns(_mockActivity);
        _mockActivity.ExecuteAsync(context, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Activity execution failed"));

        // Act
        var result =
            await _workflowEngine.ExecuteActivityAsync(activityDefinition, context,
                TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ActivityResultStatus.Failed);
        result.ErrorMessage.Should().Contain("Activity execution failed");
    }

    [Fact]
    public async Task ResumeActivityAsync_WithValidActivity_ShouldResumeAndReturnResult()
    {
        // Arrange
        var activityDefinition = CreateTestActivityDefinition("test-activity", "TaskActivity");
        var context = CreateTestActivityContext();
        var resumeInput = new Dictionary<string, object> { ["decision"] = "approved" };
        var expectedResult = ActivityResult.Success(new Dictionary<string, object> { ["resumed"] = true });

        _activityFactory.CreateActivity("TaskActivity").Returns(_mockActivity);
        _mockActivity.ResumeAsync(context, resumeInput, Arg.Any<CancellationToken>()).Returns(expectedResult);

        // Act
        var result = await _workflowEngine.ResumeActivityAsync(activityDefinition, context, resumeInput);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ActivityResultStatus.Completed);
        result.OutputData.Should().ContainKey("resumed");
        result.OutputData["resumed"].Should().Be(true);

        // Verify activity factory and resume were called
        _activityFactory.Received(1).CreateActivity("TaskActivity");
        await _mockActivity.Received(1).ResumeAsync(context, resumeInput, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResumeActivityAsync_WithActivityException_ShouldReturnFailedResult()
    {
        // Arrange
        var activityDefinition = CreateTestActivityDefinition("test-activity", "TaskActivity");
        var context = CreateTestActivityContext();
        var resumeInput = new Dictionary<string, object> { ["decision"] = "approved" };

        _activityFactory.CreateActivity("TaskActivity").Returns(_mockActivity);
        _mockActivity.ResumeAsync(context, resumeInput, Arg.Any<CancellationToken>())
            .Throws(new ArgumentException("Invalid resume data"));

        // Act
        var result = await _workflowEngine.ResumeActivityAsync(activityDefinition, context, resumeInput);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ActivityResultStatus.Failed);
        result.ErrorMessage.Should().Contain("Activity resume failed: Invalid resume data");
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_WithSingleCompletedActivity_ShouldCompleteWorkflow()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var startActivity = workflowSchema.Activities.First();

        _activityFactory.CreateActivity(startActivity.Type).Returns(_mockActivity);
        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object> { ["completed"] = true }));

        // Setup flow control - no next activity means workflow completes
        _flowControlManager.DetermineNextActivityAsync(
                workflowSchema, startActivity.Id, Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));
        // Under the new contract "no next activity" only completes the workflow when the activity has no
        // outgoing transitions; an unmatched decision with edges present is a 409. Keep the schema consistent.
        workflowSchema.Transitions.RemoveAll(t => t.From == startActivity.Id);

        // Act
        var result = await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, startActivity);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Completed);
        result.WorkflowInstance.Should().Be(workflowInstance);

        // Verify workflow completion was called
        await _lifecycleManager.Received(1).CompleteWorkflowAsync(workflowInstance, Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_WithMultipleActivities_ShouldExecuteInSequence()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var startActivity = workflowSchema.Activities.First();
        var secondActivity = workflowSchema.Activities.Skip(1).First();

        _activityFactory.CreateActivity(Arg.Any<string>()).Returns(_mockActivity);
        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(
                ActivityResult.Success(new Dictionary<string, object> { ["step"] = 1 }),
                ActivityResult.Success(new Dictionary<string, object> { ["step"] = 2 }));

        // Setup flow control sequence
        _flowControlManager.DetermineNextActivityAsync(
                workflowSchema, startActivity.Id, Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(secondActivity.Id);

        _flowControlManager.DetermineNextActivityAsync(
                workflowSchema, secondActivity.Id, Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null)); // End workflow
        // Under the new contract "no next activity" only completes the workflow when the activity has no
        // outgoing transitions; an unmatched decision with edges present is a 409. Keep the schema consistent.
        workflowSchema.Transitions.RemoveAll(t => t.From == secondActivity.Id);

        // Act
        var result = await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, startActivity);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Completed);

        // Verify both activities were executed
        await _mockActivity.Received(2).ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>());

        // Verify workflow progression
        await _lifecycleManager.Received(1).AdvanceWorkflowAsync(
            workflowInstance, secondActivity.Id, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_WithPendingActivity_ShouldReturnPendingResult()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var startActivity = workflowSchema.Activities.First();

        _activityFactory.CreateActivity(startActivity.Type).Returns(_mockActivity);
        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Pending(new Dictionary<string, object> { ["assigned"] = "user@company.com" }));

        // Act
        var result = await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, startActivity);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Pending);
        result.NextActivityId.Should().Be(startActivity.Id);
        result.RequiresExternalCompletion.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_WithFailedActivity_ShouldReturnFailedResult()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var startActivity = workflowSchema.Activities.First();

        _activityFactory.CreateActivity(startActivity.Type).Returns(_mockActivity);
        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Failed("Activity validation failed", new Dictionary<string, object>()));

        // Act
        var result = await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, startActivity);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Failed);
        result.ErrorMessage.Should().Be("Activity validation failed");

        // Verify workflow failure was handled
        await _lifecycleManager.Received(1).TransitionWorkflowStateAsync(
            workflowInstance, WorkflowStatus.Failed, "Activity validation failed", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_WithException_ShouldReturnFailedResult()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var startActivity = workflowSchema.Activities.First();

        _activityFactory.CreateActivity(startActivity.Type).Throws(new ArgumentException("Unknown activity type"));

        // Act
        var result = await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, startActivity);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Failed);
        result.ErrorMessage.Should().Contain("Unknown activity type");

        // Verify workflow failure was handled
        await _lifecycleManager.Received(1).TransitionWorkflowStateAsync(
            workflowInstance, WorkflowStatus.Failed, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResumeWorkflowExecutionAsync_WithValidResume_ShouldContinueExecution()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var currentActivity = workflowSchema.Activities.First();
        var resumeInput = new Dictionary<string, object> { ["decision"] = "approved" };

        _activityFactory.CreateActivity(currentActivity.Type).Returns(_mockActivity);
        _mockActivity.ResumeAsync(Arg.Any<ActivityContext>(), resumeInput, Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object> { ["resumed"] = true }));

        // Setup flow control - no next activity means workflow completes
        _flowControlManager.DetermineNextActivityAsync(
                workflowSchema, currentActivity.Id, Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));
        // Under the new contract "no next activity" only completes the workflow when the activity has no
        // outgoing transitions; an unmatched decision with edges present is a 409. Keep the schema consistent.
        workflowSchema.Transitions.RemoveAll(t => t.From == currentActivity.Id);

        // Set workflow status to Suspended for resume detection
        workflowInstance.UpdateStatus(WorkflowStatus.Suspended, "Paused for external completion");

        // Act - Pass isResume: true so engine calls ResumeAsync instead of ExecuteAsync
        var result = await _workflowEngine.ExecuteWorkflowAsync(
            workflowSchema, workflowInstance, currentActivity, resumeInput, isResume: true);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Completed);

        // Verify activity was resumed and workflow completed
        await _mockActivity.Received(1)
            .ResumeAsync(Arg.Any<ActivityContext>(), resumeInput, Arg.Any<CancellationToken>());
        await _lifecycleManager.Received(1).CompleteWorkflowAsync(workflowInstance, Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResumeWorkflowExecutionAsync_WithNextActivity_ShouldContinueToNextActivity()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var currentActivity = workflowSchema.Activities.First();
        var nextActivity = workflowSchema.Activities.Skip(1).First();
        var resumeInput = new Dictionary<string, object> { ["decision"] = "approved" };

        _activityFactory.CreateActivity(Arg.Any<string>()).Returns(_mockActivity);
        _mockActivity.ResumeAsync(Arg.Any<ActivityContext>(), resumeInput, Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object> { ["resumed"] = true }));
        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object> { ["next_completed"] = true }));

        // Setup flow control sequence
        _flowControlManager.DetermineNextActivityAsync(
                workflowSchema, currentActivity.Id, Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(nextActivity.Id);

        _flowControlManager.DetermineNextActivityAsync(
                workflowSchema, nextActivity.Id, Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null)); // End workflow
        // Under the new contract "no next activity" only completes the workflow when the activity has no
        // outgoing transitions; an unmatched decision with edges present is a 409. Keep the schema consistent.
        workflowSchema.Transitions.RemoveAll(t => t.From == nextActivity.Id);

        // Set workflow status to Suspended for resume detection
        workflowInstance.UpdateStatus(WorkflowStatus.Suspended, "Paused for external completion");

        // Act - Use consolidated ExecuteWorkflowAsync which auto-detects resume
        var result = await _workflowEngine.ExecuteWorkflowAsync(
            workflowSchema, workflowInstance, currentActivity, resumeInput);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Completed);

        // Verify workflow progression
        await _lifecycleManager.Received(1).AdvanceWorkflowAsync(
            workflowInstance, nextActivity.Id, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResumeWorkflowExecutionAsync_WithException_ShouldReturnFailedResult()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var currentActivity = workflowSchema.Activities.First();
        var resumeInput = new Dictionary<string, object> { ["decision"] = "approved" };

        _activityFactory.CreateActivity(currentActivity.Type).Throws(new InvalidOperationException("Resume failed"));

        // Set workflow status to Suspended for resume detection
        workflowInstance.UpdateStatus(WorkflowStatus.Suspended, "Paused for external completion");

        // Act - Use consolidated ExecuteWorkflowAsync which auto-detects resume
        var result = await _workflowEngine.ExecuteWorkflowAsync(
            workflowSchema, workflowInstance, currentActivity, resumeInput);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Failed);
        result.ErrorMessage.Should().Contain("Resume failed");

        // Verify workflow failure was handled
        await _lifecycleManager.Received(1).TransitionWorkflowStateAsync(
            workflowInstance, WorkflowStatus.Failed, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StartWorkflowAsync_WithValidDefinition_ShouldStartWorkflowSuccessfully()
    {
        // Arrange
        var workflowDefinitionId = Guid.NewGuid();
        var instanceName = "Test Workflow Instance";
        var startedBy = "test@company.com";
        var initialVariables = new Dictionary<string, object> { ["test"] = "value" };

        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var startActivity = workflowSchema.Activities.First();

        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(workflowSchema);
        _lifecycleManager.InitializeWorkflowAsync(
                workflowDefinitionId, Arg.Any<Guid>(), workflowSchema, instanceName, startedBy,
                initialVariables, Arg.Any<string?>(), Arg.Any<Dictionary<string, RuntimeOverride>?>(),
                Arg.Any<CancellationToken>())
            .Returns(workflowInstance);
        _flowControlManager.GetStartActivity(workflowSchema).Returns(startActivity);

        // Setup activity execution
        _activityFactory.CreateActivity(startActivity.Type).Returns(_mockActivity);
        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object>()));

        _flowControlManager.DetermineNextActivityAsync(
                workflowSchema, startActivity.Id, Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));
        // Under the new contract "no next activity" only completes the workflow when the activity has no
        // outgoing transitions; an unmatched decision with edges present is a 409. Keep the schema consistent.
        workflowSchema.Transitions.RemoveAll(t => t.From == startActivity.Id);

        // Act
        var result = await _workflowEngine.StartWorkflowAsync(
            workflowDefinitionId, instanceName, startedBy, initialVariables);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Completed);
        result.WorkflowInstance.Should().Be(workflowInstance);

        // Verify workflow initialization and execution
        await _persistenceService.Received(1)
            .GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        _lifecycleManager.Received(1).InitializeWorkflowAsync(
            workflowDefinitionId, Arg.Any<Guid>(), workflowSchema, instanceName, startedBy,
            initialVariables, null, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StartWorkflowAsync_WithMissingWorkflowDefinition_ShouldReturnFailedResult()
    {
        // Arrange
        var workflowDefinitionId = Guid.NewGuid();

        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<WorkflowSchema?>(null));

        // Act
        var result = await _workflowEngine.StartWorkflowAsync(
            workflowDefinitionId, "Test", "test@company.com");

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Failed);
        result.ErrorMessage.Should().Contain($"Workflow definition not found: {workflowDefinitionId}");
    }

    [Fact]
    public async Task ResumeWorkflowAsync_WithValidInstance_ShouldResumeSuccessfully()
    {
        // Arrange
        var workflowInstanceId = Guid.NewGuid();
        var activityId = "test-activity";
        var completedBy = "user@company.com";
        var input = new Dictionary<string, object> { ["decision"] = "approved" };

        var workflowInstance = CreateTestWorkflowInstance();
        workflowInstance.SetCurrentActivity(activityId, completedBy);
        workflowInstance.UpdateStatus(WorkflowStatus.Suspended, "Waiting for external completion");

        var workflowSchema = CreateTestWorkflowSchema();
        var currentActivity = workflowSchema.Activities.First(a => a.Id == activityId);

        _persistenceService.GetWorkflowInstanceAsync(workflowInstanceId, Arg.Any<CancellationToken>())
            .Returns(workflowInstance);
        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(workflowSchema);

        // Validation must pass for the resume to proceed
        _stateManager.ValidateWorkflowState(workflowInstance, activityId, WorkflowStatus.Suspended)
            .Returns(new StateValidationResult { IsValid = true });

        // Setup activity resume
        _activityFactory.CreateActivity(currentActivity.Type).Returns(_mockActivity);
        _mockActivity.ResumeAsync(Arg.Any<ActivityContext>(), input, Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object>()));

        _flowControlManager.DetermineNextActivityAsync(
                workflowSchema, activityId, Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));
        // Under the new contract "no next activity" only completes the workflow when the activity has no
        // outgoing transitions; an unmatched decision with edges present is a 409. Keep the schema consistent.
        workflowSchema.Transitions.RemoveAll(t => t.From == activityId);

        // Act
        var result = await _workflowEngine.ResumeWorkflowAsync(
            workflowInstanceId, activityId, completedBy, input);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Completed);

        // Verify persistence service calls
        await _persistenceService.Received(1)
            .GetWorkflowInstanceAsync(workflowInstanceId, Arg.Any<CancellationToken>());
        await _persistenceService.Received(1)
            .GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResumeWorkflowAsync_WithMissingWorkflowInstance_ShouldReturnFailedResult()
    {
        // Arrange
        var workflowInstanceId = Guid.NewGuid();

        _persistenceService.GetWorkflowInstanceAsync(workflowInstanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<WorkflowInstance?>(null));

        // Act
        var result = await _workflowEngine.ResumeWorkflowAsync(
            workflowInstanceId, "test-activity", "user@company.com");

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Failed);
        result.ErrorMessage.Should().Contain($"Workflow instance not found: {workflowInstanceId}");
    }

    [Fact]
    public async Task ResumeWorkflowAsync_WithWrongCurrentActivity_ShouldReturnFailedResult()
    {
        // Arrange
        var workflowInstanceId = Guid.NewGuid();
        var activityId = "test-activity";
        var differentActivityId = "different-activity";

        var workflowInstance = CreateTestWorkflowInstance();
        workflowInstance.SetCurrentActivity(differentActivityId, "user@company.com");
        workflowInstance.UpdateStatus(WorkflowStatus.Suspended, "Waiting for completion");

        var workflowSchema = CreateTestWorkflowSchema();

        _persistenceService.GetWorkflowInstanceAsync(workflowInstanceId, Arg.Any<CancellationToken>())
            .Returns(workflowInstance);
        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(workflowSchema);

        // Validation fails because activity ID doesn't match current activity
        _stateManager.ValidateWorkflowState(workflowInstance, activityId, WorkflowStatus.Suspended)
            .Returns(new StateValidationResult
            {
                IsValid = false,
                ValidationErrors = new List<string>
                    { $"Expected activity {activityId}, but current activity is {differentActivityId}" }
            });

        // Act
        var result = await _workflowEngine.ResumeWorkflowAsync(
            workflowInstanceId, activityId, "user@company.com");

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Failed);
        result.ErrorMessage.Should().Contain($"Expected activity {activityId}");
    }

    [Fact]
    public async Task ValidateWorkflowDefinitionAsync_WithValidWorkflow_ShouldReturnNoErrors()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();

        _activityFactory.CreateActivity(Arg.Any<string>()).Returns(_mockActivity);
        _mockActivity.ValidateAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ValidationResult.Success());

        // Act
        var result = await _workflowEngine.ValidateWorkflowDefinitionAsync(workflowSchema);

        // Assert
        result.IsValid.Should().BeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        await _mockActivity.Received(workflowSchema.Activities.Count).ValidateAsync(
            Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ValidateWorkflowDefinitionAsync_WithEmptyName_ShouldReportStructuralError()
    {
        var workflowSchema = CreateTestWorkflowSchema();
        workflowSchema.Name = "";
        ArrangeActivitiesValidate();

        var result = await _workflowEngine.ValidateWorkflowDefinitionAsync(workflowSchema);

        result.IsValid.Should().BeFalse();
        result.HasStructuralErrors.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == WorkflowValidationCodes.Structure);
    }

    [Fact]
    public async Task ValidateWorkflowDefinitionAsync_WithNoActivities_ShouldReportStructuralError()
    {
        var workflowSchema = CreateTestWorkflowSchema();
        workflowSchema.Activities = new List<ActivityDefinition>();
        workflowSchema.Transitions = new List<TransitionDefinition>();

        var result = await _workflowEngine.ValidateWorkflowDefinitionAsync(workflowSchema);

        result.HasStructuralErrors.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateWorkflowDefinitionAsync_CollectsEveryProblemInsteadOfStoppingAtTheFirst()
    {
        var workflowSchema = CreateTestWorkflowSchema();
        workflowSchema.Activities.Add(CreateTestActivityDefinition("test-activity", "TaskActivity")); // duplicate id
        workflowSchema.Transitions.Add(new() { Id = "dangling", From = "ghost", To = "end" });
        workflowSchema.Transitions.Add(new() { Id = "no-cond", From = "start", To = "end", Type = TransitionType.Conditional });
        ArrangeActivitiesValidate();

        var result = await _workflowEngine.ValidateWorkflowDefinitionAsync(workflowSchema);

        result.Errors.Select(e => e.Code).Should().Contain([
            WorkflowValidationCodes.Structure,
            WorkflowValidationCodes.UnknownSourceActivity,
            WorkflowValidationCodes.MissingCondition
        ]);
        result.Errors.Single(e => e.Code == WorkflowValidationCodes.UnknownSourceActivity).TransitionId.Should().Be("dangling");
    }

    [Fact]
    public async Task ValidateWorkflowDefinitionAsync_WithInvalidActivity_ShouldReportActivityInvalid()
    {
        var workflowSchema = CreateTestWorkflowSchema();
        _activityFactory.CreateActivity(Arg.Any<string>()).Returns(_mockActivity);
        _mockActivity.ValidateAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ValidationResult.Failure("assigneeGroup is required"));

        var result = await _workflowEngine.ValidateWorkflowDefinitionAsync(workflowSchema);

        result.IsValid.Should().BeFalse();
        result.HasStructuralErrors.Should().BeFalse("a draft with semantic problems is still saveable");
        result.Errors.Should().OnlyContain(e => e.Code == WorkflowValidationCodes.ActivityInvalid);
        result.Errors.Should().HaveCount(workflowSchema.Activities.Count);
        result.Errors.First().Message.Should().Contain("assigneeGroup is required");
    }

    [Fact]
    public async Task ValidateWorkflowDefinitionAsync_WithUnknownActivityType_ShouldReportItAndKeepGoing()
    {
        var workflowSchema = CreateTestWorkflowSchema();
        _activityFactory.CreateActivity("TaskActivity").Throws(new ArgumentException("Unknown activity type"));
        _activityFactory.CreateActivity(Arg.Is<string>(t => t != "TaskActivity")).Returns(_mockActivity);
        _mockActivity.ValidateAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ValidationResult.Success());

        var result = await _workflowEngine.ValidateWorkflowDefinitionAsync(workflowSchema);

        result.Errors.Should().ContainSingle(e =>
            e.Code == WorkflowValidationCodes.UnknownActivityType && e.ActivityId == "test-activity");
        await _mockActivity.Received(2).ValidateAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>());
    }

    private void ArrangeActivitiesValidate()
    {
        _activityFactory.CreateActivity(Arg.Any<string>()).Returns(_mockActivity);
        _mockActivity.ValidateAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ValidationResult.Success());
    }

    #region Unmatched decision (B3 runtime)

    /// <summary>
    /// An activity with no outgoing transition is a legitimate end of the graph: the workflow completes.
    /// </summary>
    [Fact]
    public async Task ExecuteWorkflowAsync_NoOutgoingTransitions_CompletesWorkflow()
    {
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var endActivity = workflowSchema.Activities.First(a => a.Id == "end");
        ArrangeActivityCompletesWith(endActivity, decision: "done");

        var result = await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, endActivity);

        result.Status.Should().Be(WorkflowExecutionStatus.Completed);
        await _lifecycleManager.Received(1).CompleteWorkflowAsync(workflowInstance, Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// An activity WITH outgoing transitions that none of them matched is a schema gap, not an end.
    /// The engine must refuse (409) and leave the instance exactly where it was — not complete it,
    /// not advance it, not fail it.
    /// </summary>
    [Fact]
    public async Task ExecuteWorkflowAsync_OutgoingTransitionsButNoneMatched_ThrowsConflictAndLeavesStateUntouched()
    {
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        workflowInstance.SetCurrentActivity("test-activity", "someone");
        var taskActivity = workflowSchema.Activities.First(a => a.Id == "test-activity");
        ArrangeActivityCompletesWith(taskActivity, decision: "reject");

        var act = () => _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, taskActivity);

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("No transition matches decision 'reject' from activity 'test-activity'");
        await _lifecycleManager.DidNotReceive().CompleteWorkflowAsync(Arg.Any<WorkflowInstance>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await _lifecycleManager.DidNotReceive().AdvanceWorkflowAsync(Arg.Any<WorkflowInstance>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await _lifecycleManager.DidNotReceive().TransitionWorkflowStateAsync(Arg.Any<WorkflowInstance>(),
            WorkflowStatus.Failed, Arg.Any<string>(), Arg.Any<CancellationToken>());
        workflowInstance.CurrentActivityId.Should().Be("test-activity");
        workflowInstance.Status.Should().Be(WorkflowStatus.Running);
    }

    /// <summary>
    /// The resume path has a catch-all that drives the instance to Failed. The conflict must bypass it so
    /// the caller's transaction rolls the completion back and the task stays open.
    /// </summary>
    [Fact]
    public async Task ResumeWorkflowAsync_UnmatchedDecision_PropagatesConflictWithoutFailingInstance()
    {
        var workflowInstanceId = Guid.NewGuid();
        var workflowInstance = CreateTestWorkflowInstance();
        workflowInstance.SetCurrentActivity("test-activity", "someone");
        workflowInstance.UpdateStatus(WorkflowStatus.Suspended, "Waiting");
        var workflowSchema = CreateTestWorkflowSchema();
        var taskActivity = workflowSchema.Activities.First(a => a.Id == "test-activity");

        _persistenceService.GetWorkflowInstanceAsync(workflowInstanceId, Arg.Any<CancellationToken>()).Returns(workflowInstance);
        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(workflowSchema);
        _stateManager.ValidateWorkflowState(workflowInstance, "test-activity", WorkflowStatus.Suspended)
            .Returns(new StateValidationResult { IsValid = true });
        _activityFactory.CreateActivity(taskActivity.Type).Returns(_mockActivity);
        _mockActivity.ResumeAsync(Arg.Any<ActivityContext>(), Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object> { ["decision"] = "unknown" })); // TaskActivity: decisionConditions matched nothing
        _flowControlManager.DetermineNextActivityAsync(workflowSchema, "test-activity", Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));

        var act = () => _workflowEngine.ResumeWorkflowAsync(workflowInstanceId, "test-activity", "someone",
            new Dictionary<string, object> { ["decisionTaken"] = "reject" });

        // The message names what the user submitted, not the activity's derived 'unknown'.
        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("No transition matches decision 'reject' from activity 'test-activity'");
        await _lifecycleManager.DidNotReceive().TransitionWorkflowStateAsync(Arg.Any<WorkflowInstance>(),
            WorkflowStatus.Failed, Arg.Any<string>(), Arg.Any<CancellationToken>());
        workflowInstance.CurrentActivityId.Should().Be("test-activity");
    }

    /// <summary>
    /// The start path has its own catch-all that marks the instance Failed and returns a generic error.
    /// A routing gap right after start must surface as the same 409, not as Failed + retries.
    /// </summary>
    [Fact]
    public async Task StartWorkflowAsync_UnmatchedDecision_PropagatesConflictWithoutFailingInstance()
    {
        var workflowDefinitionId = Guid.NewGuid();
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var startActivity = workflowSchema.Activities.First();

        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(workflowSchema);
        _lifecycleManager.InitializeWorkflowAsync(workflowDefinitionId, Arg.Any<Guid>(), workflowSchema, "n", "u",
                Arg.Any<Dictionary<string, object>?>(), Arg.Any<string?>(), Arg.Any<Dictionary<string, RuntimeOverride>?>(),
                Arg.Any<CancellationToken>())
            .Returns(workflowInstance);
        _flowControlManager.GetStartActivity(workflowSchema).Returns(startActivity);
        ArrangeActivityCompletesWith(startActivity, decision: "nowhere");

        var act = () => _workflowEngine.StartWorkflowAsync(workflowDefinitionId, "n", "u", correlationId: "corr-1");

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("No transition matches decision 'nowhere' from activity 'start'");
        await _lifecycleManager.DidNotReceive().TransitionWorkflowStateAsync(Arg.Any<WorkflowInstance>(),
            WorkflowStatus.Failed, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _persistenceService.DidNotReceive().GetWorkflowInstanceByCorrelationId(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Fork/Join path: a Join whose outgoing transitions none matched is the same schema gap as on the
    /// main path and must raise the same 409 instead of silently completing the workflow.
    /// </summary>
    [Fact]
    public async Task ExecuteWorkflowAsync_JoinWithOutgoingTransitionsButNoneMatched_ThrowsConflict()
    {
        var (schema, instance, taskA) = ArrangeForkJoin(joinHasOutgoingEdge: true);

        var act = () => _workflowEngine.ExecuteWorkflowAsync(schema, instance, taskA,
            new Dictionary<string, object> { ["decisionTaken"] = "done" }, isResume: true);

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("No transition matches decision '(none)' from activity 'join'");
        await _lifecycleManager.DidNotReceive().CompleteWorkflowAsync(Arg.Any<WorkflowInstance>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_JoinWithNoOutgoingTransitions_CompletesWorkflow()
    {
        var (schema, instance, taskA) = ArrangeForkJoin(joinHasOutgoingEdge: false);

        var result = await _workflowEngine.ExecuteWorkflowAsync(schema, instance, taskA,
            new Dictionary<string, object> { ["decisionTaken"] = "done" }, isResume: true);

        result.Status.Should().Be(WorkflowExecutionStatus.Completed);
        await _lifecycleManager.Received(1).CompleteWorkflowAsync(instance, null, Arg.Any<CancellationToken>());
    }

    private (WorkflowSchema schema, WorkflowInstance instance, ActivityDefinition taskA) ArrangeForkJoin(bool joinHasOutgoingEdge)
    {
        var taskA = CreateTestActivityDefinition("task-a", "TaskActivity");
        var join = CreateTestActivityDefinition("join", "JoinActivity");
        var schema = new WorkflowSchema
        {
            Id = "fj", Name = "fork-join",
            Activities = [CreateTestActivityDefinition("fork", "ForkActivity"), taskA, join, CreateTestActivityDefinition("end", "EndActivity")],
            Transitions =
            [
                new TransitionDefinition { Id = "f-a", From = "fork", To = "task-a" },
                new TransitionDefinition { Id = "a-j", From = "task-a", To = "join" }
            ]
        };
        if (joinHasOutgoingEdge)
            schema.Transitions.Add(new TransitionDefinition { Id = "j-end", From = "join", To = "end" });

        var instance = CreateTestWorkflowInstance();
        instance.SetCurrentActivity("task-a", "someone");
        instance.AddBranchActivity(new BranchActivityState { ForkId = "fork", BranchId = "b1", ActivityId = "task-a" });

        var taskActivity = Substitute.For<IWorkflowActivity>();
        taskActivity.ResumeAsync(Arg.Any<ActivityContext>(), Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object> { ["decision"] = "done" }));
        var joinActivity = Substitute.For<IWorkflowActivity>();
        joinActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object>()));
        _activityFactory.CreateActivity("TaskActivity").Returns(taskActivity);
        _activityFactory.CreateActivity("JoinActivity").Returns(joinActivity);

        _flowControlManager.DetermineNextActivityAsync(schema, "task-a", Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>("join"));
        _flowControlManager.DetermineNextActivityAsync(schema, "join", Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));

        return (schema, instance, taskA);
    }

    private void ArrangeActivityCompletesWith(ActivityDefinition activity, string decision)
    {
        _activityFactory.CreateActivity(activity.Type).Returns(_mockActivity);
        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object> { ["decision"] = decision }));
        _flowControlManager.DetermineNextActivityAsync(Arg.Any<WorkflowSchema>(), activity.Id, Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(null));
    }

    #endregion

    private ActivityDefinition CreateTestActivityDefinition(string id, string type)
    {
        return new ActivityDefinition
        {
            Id = id,
            Type = type,
            Name = $"Test {type}",
            Properties = new Dictionary<string, object>()
        };
    }

    private ActivityContext CreateTestActivityContext()
    {
        var workflowInstance = CreateTestWorkflowInstance();

        return new ActivityContext
        {
            ActivityId = "test-activity",
            WorkflowInstanceId = workflowInstance.Id,
            WorkflowInstance = workflowInstance,
            Variables = new Dictionary<string, object>(),
            Properties = new Dictionary<string, object>(),
            CurrentAssignee = "test@company.com"
        };
    }

    #region Routed-back meeting redirect

    /// <summary>
    /// An appraisal routed back from a meeting and reworked below the meeting threshold makes the
    /// tier switch pick approval directly. It must go back to its meeting instead — otherwise the
    /// meeting item stays RoutedBack forever and the meeting can never end.
    /// </summary>
    [Fact]
    public async Task ExecuteWorkflowAsync_ApprovalNextWithRoutedBackMeetingItem_ReturnsToTheMeeting()
    {
        var workflowSchema = CreateApprovalTierSchema(switchToMeetingEdge: true);
        var workflowInstance = CreateTestWorkflowInstance();
        ArrangeSwitchPicksApproval(workflowSchema, workflowInstance);

        await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, workflowSchema.Activities[0]);

        await _lifecycleManager.Received(1).AdvanceWorkflowAsync(
            workflowInstance, "pending-meeting", cancellationToken: Arg.Any<CancellationToken>());
        await _lifecycleManager.DidNotReceive().AdvanceWorkflowAsync(
            workflowInstance, "pending-approval", cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_TwoEdgesToTheSameMeeting_StillReturnsToTheMeeting()
    {
        var workflowSchema = CreateApprovalTierSchema(switchToMeetingEdge: true);
        workflowSchema.Transitions.Add(new() { Id = "switch-to-meeting-2", From = "approval-tier-switch", To = "pending-meeting" });
        var workflowInstance = CreateTestWorkflowInstance();
        ArrangeSwitchPicksApproval(workflowSchema, workflowInstance);

        await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, workflowSchema.Activities[0]);

        await _lifecycleManager.Received(1).AdvanceWorkflowAsync(
            workflowInstance, "pending-meeting", cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_NoEdgeToAMeeting_KeepsTheScheduledNextWithoutQuerying()
    {
        var workflowSchema = CreateApprovalTierSchema(switchToMeetingEdge: false);
        var workflowInstance = CreateTestWorkflowInstance();
        ArrangeSwitchPicksApproval(workflowSchema, workflowInstance);

        await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, workflowSchema.Activities[0]);

        await _lifecycleManager.Received(1).AdvanceWorkflowAsync(
            workflowInstance, "pending-approval", cancellationToken: Arg.Any<CancellationToken>());
        // No reachable meeting → the lookup is skipped, so non-meeting workflows pay no query.
        await _persistenceService.DidNotReceive().GetOpenMeetingItemActivityIdAsync(
            Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_NoOpenMeetingItem_KeepsTheScheduledNext()
    {
        var workflowSchema = CreateApprovalTierSchema(switchToMeetingEdge: true);
        var workflowInstance = CreateTestWorkflowInstance();
        ArrangeSwitchPicksApproval(workflowSchema, workflowInstance);
        _persistenceService.GetOpenMeetingItemActivityIdAsync(workflowInstance.Id, Arg.Any<CancellationToken>())
            .Returns((string?)null);

        await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, workflowSchema.Activities[0]);

        await _lifecycleManager.Received(1).AdvanceWorkflowAsync(
            workflowInstance, "pending-approval", cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_OpenItemOnAMeetingThisStepCannotReach_KeepsTheScheduledNext()
    {
        // The engine only follows an edge the schema has — it never jumps to an unreachable meeting.
        var workflowSchema = CreateApprovalTierSchema(switchToMeetingEdge: true);
        var workflowInstance = CreateTestWorkflowInstance();
        ArrangeSwitchPicksApproval(workflowSchema, workflowInstance);
        _persistenceService.GetOpenMeetingItemActivityIdAsync(workflowInstance.Id, Arg.Any<CancellationToken>())
            .Returns("some-other-meeting");

        await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, workflowSchema.Activities[0]);

        await _lifecycleManager.Received(1).AdvanceWorkflowAsync(
            workflowInstance, "pending-approval", cancellationToken: Arg.Any<CancellationToken>());
    }

    private void ArrangeSwitchPicksApproval(WorkflowSchema workflowSchema, WorkflowInstance workflowInstance)
    {
        _activityFactory.CreateActivity(Arg.Any<string>()).Returns(_mockActivity);
        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(
                ActivityResult.Success(new Dictionary<string, object>()),
                ActivityResult.Pending(new Dictionary<string, object>()));
        _flowControlManager.DetermineNextActivityAsync(
                workflowSchema, "approval-tier-switch", Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns("pending-approval");
        _persistenceService.GetOpenMeetingItemActivityIdAsync(workflowInstance.Id, Arg.Any<CancellationToken>())
            .Returns("pending-meeting");
    }

    private WorkflowSchema CreateApprovalTierSchema(bool switchToMeetingEdge)
    {
        var schema = CreateTestWorkflowSchema();
        schema.Activities = new List<ActivityDefinition>
        {
            CreateTestActivityDefinition("approval-tier-switch", ActivityTypes.SwitchActivity),
            CreateTestActivityDefinition("pending-approval", ActivityTypes.ApprovalActivity),
            CreateTestActivityDefinition("pending-meeting", ActivityTypes.MeetingActivity)
        };
        schema.Transitions = new List<TransitionDefinition>
        {
            new() { Id = "switch-to-approval", From = "approval-tier-switch", To = "pending-approval" },
            new() { Id = "meeting-to-approval", From = "pending-meeting", To = "pending-approval" }
        };
        if (switchToMeetingEdge)
            schema.Transitions.Add(new() { Id = "switch-to-meeting", From = "approval-tier-switch", To = "pending-meeting" });
        return schema;
    }

    #endregion

    private WorkflowSchema CreateTestWorkflowSchema()
    {
        return new WorkflowSchema
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Test Workflow Schema",
            Description = "Test workflow for unit testing",
            Activities = new List<ActivityDefinition>
            {
                CreateTestActivityDefinition("start", "StartActivity"),
                CreateTestActivityDefinition("test-activity", "TaskActivity"),
                CreateTestActivityDefinition("end", "EndActivity")
            },
            Transitions = new List<TransitionDefinition>
            {
                new() { Id = "start-to-test", From = "start", To = "test-activity" },
                new() { Id = "test-to-end", From = "test-activity", To = "end" }
            },
            Variables = new Dictionary<string, object>(),
            Metadata = new WorkflowMetadata
            {
                Version = "1.0.0",
                Author = "Unit Test",
                CreatedDate = DateTime.UtcNow
            }
        };
    }

    private WorkflowInstance CreateTestWorkflowInstance()
    {
        return WorkflowInstance.Create(
            Guid.NewGuid(),
            "Test Workflow Instance",
            null,
            "test@company.com",
            new Dictionary<string, object> { ["test"] = "value" });
    }

    #region Checkpoint Tests

    /// <summary>
    /// Tests that unexpected exceptions during workflow execution result in a Failed status with
    /// proper state transition and checkpoint. The engine catches all non-cancellation exceptions.
    /// </summary>
    [Fact]
    public async Task StartWorkflowAsync_UnexpectedException_ShouldReturnFailedWithCheckpoint()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var startActivity = CreateTestActivityDefinition("start", "StartActivity");

        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(workflowSchema);

        _flowControlManager.GetStartActivity(workflowSchema).Returns(startActivity);

        var workflowInstance = CreateTestWorkflowInstance();
        _lifecycleManager.InitializeWorkflowAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<WorkflowSchema>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Dictionary<string, object>>(),
                Arg.Any<string>(), Arg.Any<Dictionary<string, RuntimeOverride>>(), Arg.Any<CancellationToken>())
            .Returns(workflowInstance);

        _lifecycleManager.TransitionWorkflowStateAsync(
                Arg.Any<WorkflowInstance>(), WorkflowStatus.Failed, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);

        // Simulate exception during activity factory call - caught by ExecuteSingleActivityAsync
        // which returns ActivityResult.Failed, then ExecuteWorkflowAsync handles failure with checkpoint
        _activityFactory.CreateActivity(Arg.Any<string>())
            .Throws(new InvalidOperationException("Unexpected internal error"));

        // Act - Engine catches the exception and returns Failed (does not re-throw)
        var result = await _workflowEngine.StartWorkflowAsync(
            Guid.NewGuid(), "Test Instance", "test@company.com");

        // Assert - Engine returns Failed
        result.Should().NotBeNull();
        result.Status.Should().Be(WorkflowExecutionStatus.Failed);

        // Verify workflow was transitioned to failed state
        await _lifecycleManager.Received(1).TransitionWorkflowStateAsync(
            workflowInstance, WorkflowStatus.Failed, Arg.Any<string>(), Arg.Any<CancellationToken>());

        // Verify checkpoint was created for the failure
        await _stateManager.Received(1).CreateCheckpointAsync(
            workflowInstance, "Workflow failed", Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Tests terminal failure scenarios - when schema is not found, engine returns Failed immediately
    /// without persisting any state (no instance exists yet to transition)
    /// </summary>
    [Fact]
    public async Task StartWorkflowAsync_TerminalException_ShouldReturnFailedResultImmediately()
    {
        // Arrange
        var workflowDefinitionId = Guid.NewGuid();

        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((WorkflowSchema?)null); // Schema not found - terminal failure

        // Act
        var result = await _workflowEngine.StartWorkflowAsync(
            workflowDefinitionId, "Test Instance", "test@company.com");

        // Assert - returns Failed immediately without creating state transitions or checkpoints
        result.Status.Should().Be(WorkflowExecutionStatus.Failed);
        result.ErrorMessage.Should().Contain("Workflow definition not found");

        // Verify no state transitions occurred (no instance to transition)
        await _lifecycleManager.DidNotReceive().TransitionWorkflowStateAsync(
            Arg.Any<WorkflowInstance>(), Arg.Any<WorkflowStatus>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // Verify no checkpoints were created
        await _stateManager.DidNotReceive().CreateCheckpointAsync(
            Arg.Any<WorkflowInstance>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Tests activity execution failure leading to workflow termination with checkpoint
    /// </summary>
    [Fact]
    public async Task ExecuteWorkflowAsync_ActivityFailure_ShouldCheckpointTerminalState()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var startActivity = CreateTestActivityDefinition("start", "StartActivity");

        _activityFactory.CreateActivity("StartActivity").Returns(_mockActivity);

        // Simulate activity returning failed result
        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Failed("Critical business rule validation failed"));

        _lifecycleManager.TransitionWorkflowStateAsync(
                Arg.Any<WorkflowInstance>(), WorkflowStatus.Failed, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);

        _stateManager.CreateCheckpointAsync(
                Arg.Any<WorkflowInstance>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        // Act
        var result = await _workflowEngine.ExecuteWorkflowAsync(
            workflowSchema, workflowInstance, startActivity);

        // Assert
        result.Status.Should().Be(WorkflowExecutionStatus.Failed);
        result.ErrorMessage.Should().Be("Critical business rule validation failed");

        // Verify workflow was transitioned to failed state
        await _lifecycleManager.Received(1).TransitionWorkflowStateAsync(
            workflowInstance, WorkflowStatus.Failed,
            "Critical business rule validation failed", Arg.Any<CancellationToken>());

        // Verify terminal failure checkpoint was created
        await _stateManager.Received(1).CreateCheckpointAsync(
            workflowInstance, "Workflow failed", Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Tests successful workflow completion with checkpoint
    /// </summary>
    [Fact]
    public async Task ExecuteWorkflowAsync_WorkflowCompletion_ShouldCheckpointSuccessState()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var startActivity = CreateTestActivityDefinition("start", "StartActivity");

        _activityFactory.CreateActivity("StartActivity").Returns(_mockActivity);

        // Simulate successful activity execution that leads to completion
        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object>()));

        // Mock flow control to indicate workflow completion (no next activity)
        _flowControlManager.DetermineNextActivityAsync(
                Arg.Any<WorkflowSchema>(), Arg.Any<string>(), Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns((string?)null); // No next activity = completion
        // Under the new contract "no next activity" only completes the workflow when the activity has no
        // outgoing transitions; an unmatched decision with edges present is a 409. Keep the schema consistent.
        workflowSchema.Transitions.RemoveAll(t => t.From == startActivity.Id);

        _lifecycleManager.CompleteWorkflowAsync(Arg.Any<WorkflowInstance>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        _stateManager.CreateCheckpointAsync(
                Arg.Any<WorkflowInstance>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        // Act
        var result = await _workflowEngine.ExecuteWorkflowAsync(
            workflowSchema, workflowInstance, startActivity);

        // Assert
        result.Status.Should().Be(WorkflowExecutionStatus.Completed);

        // Verify workflow was completed
        await _lifecycleManager.Received(1).CompleteWorkflowAsync(
            workflowInstance, Arg.Any<string?>(), Arg.Any<CancellationToken>());

        // Verify completion checkpoint was created
        await _stateManager.Received(1).CreateCheckpointAsync(
            workflowInstance, "Workflow completed successfully", Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Tests that checkpoint failures during workflow termination propagate to the caller.
    /// The engine does not swallow checkpoint exceptions - they bubble up to the orchestration layer.
    /// </summary>
    [Fact]
    public async Task ExecuteWorkflowAsync_CheckpointFailure_ShouldPropagateException()
    {
        // Arrange
        var workflowSchema = CreateTestWorkflowSchema();
        var workflowInstance = CreateTestWorkflowInstance();
        var startActivity = CreateTestActivityDefinition("start", "StartActivity");

        _activityFactory.CreateActivity("StartActivity").Returns(_mockActivity);

        _mockActivity.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Failed("Activity validation failed"));

        _lifecycleManager.TransitionWorkflowStateAsync(
                Arg.Any<WorkflowInstance>(), WorkflowStatus.Failed, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);

        // Simulate checkpoint failure (DB write fails)
        _stateManager.CreateCheckpointAsync(
                Arg.Any<WorkflowInstance>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("Database connection failed")));

        // Act & Assert - Checkpoint exception propagates since engine has no try-catch around checkpoints
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _workflowEngine.ExecuteWorkflowAsync(workflowSchema, workflowInstance, startActivity));

        // Verify workflow state transition still occurred before the checkpoint call
        await _lifecycleManager.Received(1).TransitionWorkflowStateAsync(
            workflowInstance, WorkflowStatus.Failed,
            "Activity validation failed", Arg.Any<CancellationToken>());

        // Verify checkpoint was attempted
        await _stateManager.Received(1).CreateCheckpointAsync(
            workflowInstance, "Workflow failed", Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Tests retry scenario after transient failure - workflow should be recoverable
    /// </summary>
    [Fact]
    public async Task ResumeWorkflowAsync_AfterTransientFailure_ShouldResumeSuccessfully()
    {
        // Arrange
        var workflowInstanceId = Guid.NewGuid();
        var activityId = "test-activity"; // Must match an activity in the test schema
        var workflowInstance = CreateTestWorkflowInstance();
        workflowInstance.SetCurrentActivity(activityId);
        workflowInstance.UpdateStatus(WorkflowStatus.Suspended, "Transient network error");

        var workflowSchema = CreateTestWorkflowSchema();

        _persistenceService.GetWorkflowInstanceAsync(workflowInstanceId, Arg.Any<CancellationToken>())
            .Returns(workflowInstance);

        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(workflowSchema);

        _stateManager.ValidateWorkflowState(
                workflowInstance, activityId, WorkflowStatus.Suspended)
            .Returns(new StateValidationResult { IsValid = true });

        _activityFactory.CreateActivity("TaskActivity").Returns(_mockActivity);

        // Simulate successful retry - ResumeWorkflowAsync calls ExecuteWorkflowAsync with isResume=true
        // so engine calls ResumeAsync on the activity
        _mockActivity.ResumeAsync(Arg.Any<ActivityContext>(), Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object>()));

        _flowControlManager.DetermineNextActivityAsync(
                Arg.Any<WorkflowSchema>(), Arg.Any<string>(), Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns((string?)null); // Workflow completes
        // Under the new contract "no next activity" only completes the workflow when the activity has no
        // outgoing transitions; an unmatched decision with edges present is a 409. Keep the schema consistent.
        workflowSchema.Transitions.RemoveAll(t => t.From == activityId);

        _lifecycleManager.CompleteWorkflowAsync(Arg.Any<WorkflowInstance>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        _stateManager.CreateCheckpointAsync(
                Arg.Any<WorkflowInstance>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        // Act
        var result = await _workflowEngine.ResumeWorkflowAsync(
            workflowInstanceId, activityId, "test@company.com");

        // Assert
        result.Status.Should().Be(WorkflowExecutionStatus.Completed);

        // Verify completion checkpoint was created
        await _stateManager.Received(1).CreateCheckpointAsync(
            workflowInstance, "Workflow completed successfully", Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A committee round that could never resolve must reach the caller as an exception, so the submit that
    /// led to it rolls back. Turning it into WorkflowStatus.Failed would kill the instance: Failed is terminal.
    /// </summary>
    [Fact]
    public async Task ResumeWorkflowAsync_WhenTheNextApprovalRoundCannotResolve_PropagatesAndDoesNotFailTheWorkflow()
    {
        var workflowInstanceId = Guid.NewGuid();
        var activityId = "test-activity";
        var workflowInstance = CreateTestWorkflowInstance();
        workflowInstance.SetCurrentActivity(activityId);
        workflowInstance.UpdateStatus(WorkflowStatus.Suspended, "Waiting for submit");
        var workflowSchema = CreateTestWorkflowSchema();

        _persistenceService.GetWorkflowInstanceAsync(workflowInstanceId, Arg.Any<CancellationToken>())
            .Returns(workflowInstance);
        _persistenceService.GetSchemaByVersionIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(workflowSchema);
        _stateManager.ValidateWorkflowState(workflowInstance, activityId, WorkflowStatus.Suspended)
            .Returns(new StateValidationResult { IsValid = true });

        // The submitted task completes, then the approval activity it leads to refuses to open.
        _activityFactory.CreateActivity("TaskActivity").Returns(_mockActivity);
        _mockActivity.ResumeAsync(Arg.Any<ActivityContext>(), Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns(ActivityResult.Success(new Dictionary<string, object>()));
        _flowControlManager.DetermineNextActivityAsync(
                Arg.Any<WorkflowSchema>(), activityId, Arg.Any<ActivityResult>(),
                Arg.Any<Dictionary<string, object>>(), Arg.Any<CancellationToken>())
            .Returns("end");
        var approval = Substitute.For<IWorkflowActivity>();
        approval.ExecuteAsync(Arg.Any<ActivityContext>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ApprovalRoundUnresolvableException("Committee cannot decide this appraisal"));
        _activityFactory.CreateActivity("EndActivity").Returns(approval);

        var act = () => _workflowEngine.ResumeWorkflowAsync(workflowInstanceId, activityId, "submitter");

        await act.Should().ThrowAsync<ApprovalRoundUnresolvableException>();
        await _lifecycleManager.DidNotReceive().TransitionWorkflowStateAsync(
            Arg.Any<WorkflowInstance>(), WorkflowStatus.Failed, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    #endregion

}