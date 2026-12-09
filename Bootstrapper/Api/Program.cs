using Api.Health;
using Appraisal.Infrastructure;
using Auth.Infrastructure;
using Reporting;
using Common;
using Document.Data;
using Hangfire;
using MassTransit;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Request.Infrastructure;
using Collateral.Data;
using Scalar.AspNetCore;
using Dapper;
using Shared.Configuration;
using Shared.Configurations;
using Shared.Data;
using Shared.Data.Dapper;
using Shared.Data.Outbox;
using Shared.Logging;
using Shared.Scheduling;
using Shared.Security;
using Integration.Application.EventHandlers.Outbound;
using Appraisal.Application.EventHandlers;
using Common.Application.EventHandlers;
using Shared.Messaging.Events;
using Shared.Messaging.Filters;
using Shared.Messaging.Services;
using Workflow.Data;
using Workflow.EventHandlers;
using Shared.Observability;
using Auth.Infrastructure.HealthChecks;
using Notification.Infrastructure.Email.HealthChecks;
using Integration.Infrastructure.HealthChecks;
using Microsoft.AspNetCore.HttpLogging;
using OrderedEndpoints = Integration.FailedMessages.OrderedEndpoints;

var builder = WebApplication.CreateBuilder(args);

// Decrypt any ENC:v1: configuration secrets before anything reads connection strings / options.
// No-ops when nothing is encrypted (Development / tests).
builder.Configuration.AddDecryptedSecrets();

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Needed by HttpUserEnricher below (reads the authenticated user off the current request).
builder.Services.AddHttpContextAccessor();

builder.Host.UseSerilog((context, services, config) => config
    .ReadFrom.Configuration(context.Configuration)
    // The framework's own Error line for a 409 (we already log it once, at Warning).
    .Filter.ByExcluding(FrameworkConflictLogFilter.ShouldDrop)
    .Enrich.With(new HttpUserEnricher(services.GetRequiredService<IHttpContextAccessor>()))
    .Enrich.With(new RequestIdBackfillEnricher())
    // Added in code, not via the "WithMachineName" config method — that method never resolved
    // (no Serilog.Enrichers.Environment package referenced), so MachineName was always NULL.
    .Enrich.WithProperty("MachineName", Environment.MachineName)
    // Build label (e.g. v6.3.0) on every log event, so a log line says which release wrote it.
    .Enrich.WithProperty("AppVersion", AppVersion.Version));

// HTTP request/response logging for external-facing /api/* endpoints (LOS/CLS). No headers are
// captured — Authorization must never reach the log table. Binary/multipart bodies are skipped
// automatically by the middleware's default media-type allow-list. Wired into the pipeline via
// UseWhen below so it only runs for /api paths.
// Won't fix: request/response bodies can still contain customer PII (names, addresses, etc.) —
// accepted by the product owner as a tradeoff for LOS/CLS integration debuggability. dbo.Logs
// access is already restricted to the LOGS_VIEW permission; no further redaction planned. This log
// line is Information level, so it does NOT land in the production File sink (restrictedToMinimumLevel:
// Warning there — see appsettings.Production.json.template) — only in the DB, which is the only place
// this PII was ever meant to be readable from.
builder.Services.AddHttpLogging(options =>
{
    options.LoggingFields = HttpLoggingFields.RequestMethod | HttpLoggingFields.RequestPath |
                             HttpLoggingFields.RequestQuery | HttpLoggingFields.ResponseStatusCode |
                             HttpLoggingFields.Duration | HttpLoggingFields.RequestBody |
                             HttpLoggingFields.ResponseBody;
    options.CombineLogs = true; // one event per request instead of separate request/response lines
    options.RequestBodyLogLimit = 32 * 1024;
    options.ResponseBodyLogLimit = 32 * 1024;
});

// Add shared services (time abstraction, security, etc.)
builder.Services.AddSharedServices(builder.Configuration);

// Dapper type handlers — DateOnly columns are returned by SqlClient as DateTime.
SqlMapper.AddTypeHandler(new DateOnlyTypeHandler());
builder.Services.AddHangfire(builder.Configuration);

// Common services: carter, mediatR, fluentvalidators, etc.
var apiAssembly = typeof(Program).Assembly;
var requestAssembly = typeof(RequestModule).Assembly;
var authAssembly = typeof(AuthModule).Assembly;
var notificationAssembly = typeof(NotificationModule).Assembly;
var parameterAssembly = typeof(ParameterModule).Assembly;
var documentAssembly = typeof(DocumentModule).Assembly;
var workflowAssembly = typeof(WorkflowModule).Assembly;
var collateralAssembly = typeof(CollateralModule).Assembly;
var appraisalAssembly = typeof(AppraisalModule).Assembly;
var integrationAssembly = typeof(IntegrationModule).Assembly;
var commonAssembly = typeof(CommonModule).Assembly;
var reportingAssembly = typeof(ReportingModule).Assembly;

// Cross-module catalog of recurring jobs, populated by each UseModuleRecurringJobs<T>() below and
// read by the job-schedule admin endpoints. Must be registered before those Use* calls run.
builder.Services.AddJobScheduleRegistry();

builder.Services.AddCarterWithAssemblies(apiAssembly, requestAssembly, authAssembly, notificationAssembly,
    parameterAssembly, documentAssembly, workflowAssembly, collateralAssembly, appraisalAssembly, integrationAssembly,
    commonAssembly, reportingAssembly);
builder.Services.AddMediatRWithAssemblies(apiAssembly, requestAssembly, authAssembly, notificationAssembly,
    parameterAssembly, documentAssembly, workflowAssembly, collateralAssembly, appraisalAssembly, integrationAssembly,
    commonAssembly, reportingAssembly);

builder.Services.AddStackExchangeRedisCache(options =>
{
    options.Configuration = builder.Configuration.GetConnectionString("Redis");
});

// builder.Services.AddMassTransitWithAssemblies(builder.Configuration, requestAssembly, authAssembly,
//     notificationAssembly);

builder.Services.AddScoped<ISqlConnectionFactory>(provider =>
    new SqlConnectionFactory(builder.Configuration.GetConnectionString("Database")!));

// Integration event outbox (per-module persistent outbox)
builder.Services.AddScoped<IOutboxScope, OutboxScope>();
builder.Services.AddScoped<IIntegrationEventOutbox, IntegrationEventOutbox>();
builder.Services.AddScoped(typeof(InboxGuard<>));

// Failed Messages collector discover-fallback (design §3 step 1): records every receive endpoint this
// node opens, for when the RabbitMQ management tag isn't set yet. Registered both as itself (the
// collector's constructor injection) and via AddReceiveEndpointObserver (so MassTransit's own container
// wiring connects it to the bus) — same singleton instance either way.
builder.Services.AddSingleton<ReceiveEndpointDiscoveryObserver>();
builder.Services.AddReceiveEndpointObserver<ReceiveEndpointDiscoveryObserver>(
    sp => sp.GetRequiredService<ReceiveEndpointDiscoveryObserver>());

// MUST be registered before the IntegrationEventDeliveryService hosted services below: .NET starts
// hosted services in registration order and stops them in reverse, so the bus now starts first and
// stops last — a delivery service can no longer publish into a bus that has already stopped during
// shutdown. (The delivery services also link IHostApplicationLifetime.ApplicationStopping as
// defence in depth, in case this ordering is ever disturbed again.)
builder.Services.AddMassTransit(config =>
{
    config.SetKebabCaseEndpointNameFormatter();

    config.AddConsumers(requestAssembly, authAssembly, notificationAssembly, workflowAssembly, documentAssembly,
        collateralAssembly, appraisalAssembly, integrationAssembly, commonAssembly);
    config.AddSagaStateMachines(requestAssembly, authAssembly, notificationAssembly, workflowAssembly, documentAssembly,
        collateralAssembly, appraisalAssembly, integrationAssembly);
    config.AddSagas(requestAssembly, authAssembly, notificationAssembly, workflowAssembly, documentAssembly,
        collateralAssembly, appraisalAssembly, integrationAssembly);
    config.AddActivities(requestAssembly, authAssembly, notificationAssembly, workflowAssembly, documentAssembly,
        collateralAssembly, appraisalAssembly, integrationAssembly);

    config.UsingRabbitMq((context, configurator) =>
    {
        configurator.Host(new Uri(builder.Configuration["RabbitMQ:Host"]!), host =>
        {
            host.Username(builder.Configuration["RabbitMQ:Username"]!);
            host.Password(builder.Configuration["RabbitMQ:Password"]!);
        });

        configurator.PrefetchCount = 16;

        // Non-transient exceptions: data must change before retry can succeed.
        // Skip retries — go straight to dead-letter for ops triage.
        static void IgnoreNonTransient(IRetryConfigurator r)
        {
            r.Ignore<Shared.Exceptions.ConflictException>();
            r.Ignore<Collateral.CollateralMasters.Exceptions.MissingIdentityKeyException>();
            // A permanent SMTP rejection (5xx, e.g. message size) gets the same answer on every retry (#624).
            r.Ignore<MailKit.Net.Smtp.SmtpCommandException>(Notification.Infrastructure.Email.SmtpFailures.IsPermanent);
        }

        configurator.UseMessageRetry(r =>
        {
            r.Exponential(5,
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(5));
            IgnoreNonTransient(r);
        });

        // For every partitioned endpoint below: retries INSIDE the partition (see there). The partition is held
        // while it waits, so every appraisal hashing to it waits too and each waiting message holds one of the
        // endpoint's 16 concurrency slots. Hence ~18s of waits rather than the bus's longer exponential policy
        // (per-attempt time can exceed the waits: EF's retrying strategy runs inside each attempt on
        // webhook-dispatch, appraisal-status-dashboard and workflow-instance-variables, and on webhook-dispatch
        // each HTTP call can take ~30s under the standard resilience handler). Its Ignore list MUST stay a subset
        // of the bus policy's: an exception ignored here is handed to the bus retry, which runs OUTSIDE the
        // partition and reorders (verified).
        static void RetryInsidePartition(IRetryConfigurator r)
        {
            r.Intervals(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(10));
            IgnoreNonTransient(r);
        }

        // Single partitioned endpoint for webhook ordering per appraisal.
        // WebhookDispatchConsumer is marked [ExcludeFromConfigureEndpoints] so ConfigureEndpoints
        // above does not create separate per-message queues for these two event types.
        // Partitioned by AppraisalId so per-appraisal ordering holds on the single consuming node.
        // Each app node has its own RabbitMQ broker (no clustering) → no competing consumers, so the
        // in-process partitioner alone is sufficient; no SingleActiveConsumer needed.
        configurator.ReceiveEndpoint(OrderedEndpoints.WebhookDispatch, e =>
        {
            var partitioner = e.CreatePartitioner(16);
            e.UseMessageRetry(RetryInsidePartition);
            e.ConfigureConsumer<WebhookDispatchConsumer>(context);
            e.UsePartitioner<AppraisalCreatedIntegrationEvent>(partitioner, m => m.Message.AppraisalId);
            e.UsePartitioner<AppraisalStatusChangedIntegrationEvent>(partitioner, m => m.Message.AppraisalId);
            e.UsePartitioner<AppraisalPmaUpdatedIntegrationEvent>(partitioner, m => m.Message.AppraisalId);
        });

        // ---------------------------------------------------------------------
        // Ordering-critical endpoints. Each app node has its own RabbitMQ broker (no clustering),
        // so every queue is drained by a single consumer — an in-process partitioner is sufficient.
        // It serializes messages per AppraisalId (parallel across appraisals) even though the node
        // processes ConcurrentMessageLimit (= PrefetchCount = 16) in parallel. Each consumer is
        // marked [ExcludeFromConfigureEndpoints] so ConfigureEndpoints does not also auto-create a
        // default (unordered) queue for it.
        //
        // Every partitioned endpoint (webhook-dispatch above and #2-#7) also retries at endpoint level
        // (RetryInsidePartition, declared before ConfigureConsumer and UsePartitioner, the only order that has
        // been verified; keep it, and add it to any new ordering-critical endpoint). The bus-level retry sits
        // OUTSIDE the partitioner, so a failed message leaves its partition while it waits and the next message
        // for the same appraisal overtakes it. An endpoint-level retry runs inside the partition and holds it, and
        // does not stack with the bus retry: its attempts are all a message gets. Verified against RabbitMQ with
        // MassTransit 8.4.1; PartitionedRetryOrderingTests re-checks that framework behaviour on its own in-memory
        // bus in the same order, but nothing checks this file's wiring.
        // ---------------------------------------------------------------------

        // #2 External cycle tracking — close-before-open must not silently no-op and
        // corrupt cycle counts / SLA business-minutes.
        configurator.ReceiveEndpoint(OrderedEndpoints.AppraisalExtCycle, e =>
        {
            var partitioner = e.CreatePartitioner(16);
            e.UseMessageRetry(RetryInsidePartition);
            e.ConfigureConsumer<ExternalCycleTrackingHandler>(context);
            e.UsePartitioner<WorkflowTransitionedIntegrationEvent>(
                partitioner, m => m.Message.AppraisalId ?? m.Message.WorkflowInstanceId);
        });

        // #3 Appraisal sync — all events that mutate the appraisal + its active AppraisalAssignment
        // row are co-located on ONE partitioned endpoint so they serialize per appraisal:
        //   - WorkflowTransitioned: appraisal status sync + assignment-status transitions + the
        //     assignment-level SLADueDate stamp. (Out-of-order transitions must not overwrite the
        //     authoritative Appraisals.Status with a stale value — preserved by per-AppraisalId order.)
        //   - CompanyAssigned / InternalAssigned / InternalFollowupAssigned: the engagement events that
        //     mutate the SAME AppraisalAssignment row (eliminates the cross-type field-clobber race).
        // Co-locating WorkflowTransitioned with CompanyAssigned also fixes the stamp race: CompanyAssigned
        // is staged in the outbox before the transition (earlier OccurredAt), so it is delivered first and,
        // serialized here, sets the assignment to Assigned before the transition handler stamps SLADueDate
        // at the window's start activity (otherwise the Pending guard would skip the stamp).
        configurator.ReceiveEndpoint(OrderedEndpoints.AppraisalSync, e =>
        {
            var partitioner = e.CreatePartitioner(16);
            e.UseMessageRetry(RetryInsidePartition);
            e.ConfigureConsumer<WorkflowTransitionedIntegrationEventHandler>(context);
            e.ConfigureConsumer<CompanyAssignedIntegrationEventHandler>(context);
            e.ConfigureConsumer<InternalAssignedIntegrationEventHandler>(context);
            e.ConfigureConsumer<InternalFollowupAssignedIntegrationEventHandler>(context);
            e.UsePartitioner<WorkflowTransitionedIntegrationEvent>(
                partitioner, m => m.Message.AppraisalId ?? m.Message.WorkflowInstanceId);
            e.UsePartitioner<CompanyAssignedIntegrationEvent>(partitioner, m => m.Message.AppraisalId);
            e.UsePartitioner<InternalAssignedIntegrationEvent>(partitioner, m => m.Message.AppraisalId);
            e.UsePartitioner<InternalFollowupAssignedIntegrationEvent>(partitioner, m => m.Message.AppraisalId);
        });

        // #4 Dashboard status counter — the decrement-old/increment-new bucket move is not
        // commutative; serialize per appraisal so out-of-order transitions don't drift counts.
        configurator.ReceiveEndpoint(OrderedEndpoints.AppraisalStatusDashboard, e =>
        {
            var partitioner = e.CreatePartitioner(16);
            e.UseMessageRetry(RetryInsidePartition);
            e.ConfigureConsumer<AppraisalStatusChangedDashboardHandler>(context);
            e.UsePartitioner<AppraisalStatusChangedIntegrationEvent>(partitioner, m => m.Message.AppraisalId);
        });

        // #5 Assignment SLA recalculation — unconditionally re-stamps AppraisalAssignment.SLADueDate
        // whenever an appointment-anchored group-window deadline shifts due to a reschedule.
        // Partitioned by AppraisalId so per-appraisal ordering holds.
        configurator.ReceiveEndpoint(OrderedEndpoints.AppraisalSlaRecalc, e =>
        {
            var partitioner = e.CreatePartitioner(16);
            e.UseMessageRetry(RetryInsidePartition);
            e.ConfigureConsumer<AssignmentSlaRecalculatedIntegrationEventConsumer>(context);
            e.UsePartitioner<AssignmentSlaRecalculatedIntegrationEvent>(partitioner, m => m.Message.AppraisalId);
        });

        // #6 WorkflowInstance variable feeders. All three consumers read-modify-write the SAME
        // WorkflowInstance row — the first two write Variables, AppraisalCreated additionally runs
        // an entire workflow resume inside the optimistic window — guarded only by RowVersion.
        // AppraisalCreated and AppraisalValueChanged are staged into the SAME outbox transaction on
        // the CI carry-forward path (PricingAnalysis.CloneForGroup raises AppraisalFinalValuesChanged
        // during appraisal creation), so on separate queues they ran concurrently and the slow resume
        // lost the race — DbUpdateConcurrencyException on every CI submit.
        //
        // One endpoint + ONE SHARED partitioner makes them mutually exclusive per workflow instance.
        // The partitioner must be a single instance across all three UsePartitioner calls; separate
        // CreatePartitioner calls give no cross-type serialization at all.
        //
        // Partition key is the WORKFLOW key (CorrelationId = Appraisal.RequestId = Request.Id), not
        // AppraisalId: the contended resource is the WorkflowInstance row, which is keyed by
        // correlation id. This key is equal-or-coarser than the AppraisalId used previously, so the
        // per-appraisal ordering these endpoints used to guarantee is preserved as a subset.
        //
        // All three consumers are [ExcludeFromConfigureEndpoints] so ConfigureEndpoints does not
        // also create unordered auto-queues for them.
        configurator.ReceiveEndpoint(OrderedEndpoints.WorkflowInstanceVariables, e =>
        {
            var partitioner = e.CreatePartitioner(16);
            e.UseMessageRetry(RetryInsidePartition);

            e.ConfigureConsumer<AppraisalCreatedIntegrationEventConsumer>(context);
            e.ConfigureConsumer<AppraisalValueChangedIntegrationEventConsumer>(context);
            e.ConfigureConsumer<AppointmentDateChangedIntegrationEventConsumer>(context);

            e.UsePartitioner<AppraisalCreatedIntegrationEvent>(partitioner, m => m.Message.RequestId);
            e.UsePartitioner<AppraisalValueChangedIntegrationEvent>(partitioner, m => m.Message.CorrelationId);
            e.UsePartitioner<AppointmentDateChangedIntegrationEvent>(partitioner, m => m.Message.CorrelationId);
        });

        // #7 PMA external-sync status round-trip — the Integration module's WebhookDispatchConsumer
        // publishes this after every PMA save's delivery attempt. Partitioned by AppraisalId so
        // multiple round-tripped status events for the same appraisal serialize relative to EACH
        // OTHER (no out-of-order overwrite between two delivery outcomes). This does NOT order
        // against the synchronous "Pending" write the PMA save command handler makes outside this
        // partition — a stale Delivered/Failed can briefly overwrite a newer save's Pending until
        // that save's own status event arrives; self-correcting, not a data-loss risk. Consumer is
        // [ExcludeFromConfigureEndpoints] to prevent ConfigureEndpoints from also creating an
        // unordered auto-queue.
        configurator.ReceiveEndpoint(OrderedEndpoints.PmaSyncStatus, e =>
        {
            var partitioner = e.CreatePartitioner(16);
            e.UseMessageRetry(RetryInsidePartition);
            e.ConfigureConsumer<PmaExternalSyncStatusChangedIntegrationEventHandler>(context);
            e.UsePartitioner<PmaExternalSyncStatusChangedIntegrationEvent>(partitioner, m => m.Message.AppraisalId);
        });

        // In-memory outbox removed — using per-module persistent outbox via IntegrationEventDeliveryService

        // MUST be last: MassTransit applies bus-level filters (UseMessageRetry above) only to
        // endpoints configured after they are declared. Called earlier, the auto-configured
        // consumer endpoints were built without the retry filter, so a transient/concurrency
        // failure dead-lettered on the first attempt. Explicit ReceiveEndpoint blocks above are
        // unaffected — their consumers are [ExcludeFromConfigureEndpoints].
        configurator.ConfigureEndpoints(context);
    });
});

// Registered after AddMassTransit (see the comment above it) so these stop before the bus does.
builder.Services.AddHostedService<IntegrationEventDeliveryService<RequestDbContext>>();
builder.Services.AddHostedService<IntegrationEventDeliveryService<AppraisalDbContext>>();
builder.Services.AddHostedService<IntegrationEventDeliveryService<DocumentDbContext>>();
builder.Services.AddHostedService<IntegrationEventDeliveryService<WorkflowDbContext>>();
builder.Services.AddHostedService<IntegrationEventDeliveryService<CollateralDbContext>>();
builder.Services.AddHostedService<IntegrationEventDeliveryService<Reporting.Data.ReportingDbContext>>();

// Module services: request, etc.
builder.Services
    .AddRequestModule(builder.Configuration)
    .AddAuthModule(builder.Configuration)
    .AddNotificationModule(builder.Configuration)
    .AddParameterModule(builder.Configuration)
    .AddDocumentModule(builder.Configuration)
    .AddWorkflowModule(builder.Configuration)
    .AddCollateralModule(builder.Configuration)
    .AddAppraisalModule(builder.Configuration)
    .AddIntegrationModule(builder.Configuration)
    .AddCommonModule(builder.Configuration)
    .AddReportingModule(builder.Configuration);

// Shared Data Protection keyring (persisted via AuthDbContext) — required when running behind a
// load balancer so antiforgery cookies and OpenIddict reference tokens issued on one node can be
// read by the others. MUST come after AddAuthModule so AuthDbContext is registered.
builder.Services.AddSharedDataProtection<AuthDbContext>(builder.Configuration);

// Warn at startup if any known secret key is still plaintext (outside Development).
builder.Services.AddPlaintextSecretAudit(builder.Environment);

// Reverse-proxy / load-balancer headers (IIS ARR, Nginx, etc.).
// Allows OpenIddict discovery + HTTPS redirection to reflect the public scheme/host.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // Trust proxies within the deployment network. Tighten via KnownProxies/KnownNetworks
    // (configured per-environment) once the LB IPs are pinned.
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

// /health/details: the server itself (loopback) or a signed-in user with LOGS_VIEW. Denial keeps the default
// semantics: AuthorizationMiddleware answers 401 to an unauthenticated caller and 403 to a signed-in one.
builder.Services.AddAuthorizationBuilder().AddPolicy("HealthDetails", policy => policy.RequireAssertion(context =>
    // SECURITY: trusts X-Forwarded-For — KnownProxies/KnownNetworks are cleared (see ForwardedHeadersOptions above), so anyone can spoof 127.0.0.1 until they are set to the F5 IPs (planned follow-up). Also relies on IIS in-process hosting: out-of-process would make every request loopback.
    // The second half mirrors the "LogsView" policy in AuthModule (authenticated + permissions=LOGS_VIEW); keep the two in step.
    (context.Resource is HttpContext http && HealthAccess.IsLoopback(http.Connection.RemoteIpAddress))
    || (context.User.Identity?.IsAuthenticated == true && context.User.HasClaim("permissions", "LOGS_VIEW"))));

// Configure JSON serialization
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.DefaultIgnoreCondition =
        System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    options.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});

builder.Services.AddExceptionHandler<CustomExceptionHandler>();

// Observability: OpenTelemetry metrics + tracing
builder.Services.AddObservability(builder.Configuration, builder.Environment);

builder.Services.AddHealthChecks()
    .AddSqlServer(
        builder.Configuration.GetConnectionString("Database")!,
        name: "sqlserver",
        tags: ["db", "ready"])
    .AddRedis(
        builder.Configuration.GetConnectionString("Redis")!,
        "redis",
        tags: ["cache", "ready"])
    // RabbitMQ messaging readiness is covered by MassTransit's own "masstransit-bus" health check
    // (auto-registered by AddMassTransit, tagged "ready"), which probes the real bus connection.
    // The AspNetCore.HealthChecks.RabbitMQ check is not used: its v9 overload resolves a
    // RabbitMQ.Client.IConnection from DI, which MassTransit does not register.
    // External integrations (LDAP / SMTP / SFTP). Tagged "external", NOT "ready": an outage here
    // surfaces in /health and /health/external but must not pull a node out of LB rotation.
    .AddAuthHealthChecks()
    .AddNotificationHealthChecks()
    .AddIntegrationHealthChecks();

// Multipart parsing has its own ceiling, and it is not the one the upload endpoints raise: they
// lift the *body* cap per endpoint, while ReadFormAsync measures the form against FormOptions.
// The 128 MB default sits above today's limit, so nothing is gated by it — but the moment
// FileStorage:MaxFileSizeBytes is raised past it, ReadFormAsync throws InvalidDataException, which
// no exception-handler arm matches, and a plain "file too large" turns into a 500 with a raw
// framework message. Tying it to the same number keeps the two from drifting apart.
builder.Services.Configure<FormOptions>(options =>
{
    var uploadBodyLimit = builder.Configuration
        .GetSection(FileStorageConfiguration.SectionName)
        .Get<FileStorageConfiguration>()?.MaxRequestBodyBytes
        ?? new FileStorageConfiguration().MaxRequestBodyBytes;

    // Raise only. This is a global setting and every other multipart endpoint sits under it, so
    // pinning it to the document-upload number would quietly lower the ceiling for all of them the
    // day that number is smaller than the framework default.
    options.MultipartBodyLengthLimit = Math.Max(options.MultipartBodyLengthLimit, uploadBodyLimit);
});

var corsConfig = builder.Configuration
    .GetSection(CorsConfiguration.SectionName)
    .Get<CorsConfiguration>() ?? new CorsConfiguration();

// Note this list does double duty: UseHangfireDashboardFraming turns it into the frame-ancestors
// directive on /hangfire, so an origin added here to let some other front-end call the API also
// gains the right to embed the background-job dashboard. Split the two if that ever stops being
// what you want.
builder.Services.AddCors(options =>
{
    options.AddPolicy("SPAPolicy",
        policy =>
        {
            policy
                .WithOrigins(corsConfig.AllowedOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .WithExposedHeaders(Auth.Infrastructure.Session.AppSessionEvents.SessionEndHeader)
                .AllowCredentials(); // Required for SignalR
        });
});

var app = builder.Build();

// Configure the HTTP request pipeline.
// OpenAPI document (/openapi/v1.json) + Scalar API reference UI (/scalar) are exposed in
// all environments so other systems can consume the API contract as documentation.
// NOTE: these endpoints are unauthenticated — restrict the /openapi and /scalar paths at the
// reverse proxy (F5/IIS) if the API surface should not be publicly reachable.
// AllowAnonymous bypasses the global fallback authorization policy ("Spa": browser session / dev header only;
// machine tokens need a named policy such as Integration).
app.MapOpenApi().AllowAnonymous();
app.MapScalarApiReference(options => options.WithTitle("Collateral Appraisal System API"))
    .AllowAnonymous();
//if (app.Environment.IsDevelopment()) app.UseDeveloperExceptionPage();

// Must be first: rewrites Request.Scheme / RemoteIp from X-Forwarded-* before any downstream
// middleware (HTTPS redirection, OpenIddict discovery, authn) makes scheme-dependent decisions.
app.UseForwardedHeaders();

app.UseHttpsRedirection();

// Configure static file serving based on storage mode
var fileStorageConfig = app.Configuration
    .GetSection(FileStorageConfiguration.SectionName)
    .Get<FileStorageConfiguration>();

if (fileStorageConfig?.Mode == StorageMode.Nas
    && !string.IsNullOrEmpty(fileStorageConfig.NasBasePath))
{
    if (Directory.Exists(fileStorageConfig.NasBasePath))
    {
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(fileStorageConfig.NasBasePath),
            RequestPath = ""
        });
        Log.Information("Static files served from NAS: {NasBasePath}", fileStorageConfig.NasBasePath);
    }
    else
    {
        Log.Warning("NAS path is not accessible: {NasBasePath}. Falling back to local storage.",
            fileStorageConfig.NasBasePath);
        app.UseStaticFiles();
    }
}
else
{
    app.UseStaticFiles();
}

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(
        Path.Combine(AppContext.BaseDirectory, "Assets")),
    RequestPath = "/Assets"
});

app.UseCors("SPAPolicy");
app.UseMiddleware<CorrelationIdMiddleware>();

// Must stay above UseRouting (see gotcha_middleware_after_userouting_never_runs) — placed after
// CorrelationIdMiddleware so the combined log line carries CorrelationId, and before
// UseExceptionHandler so a 500 written by the handler is still captured with its response body.
// Scoped to /api/v1 and /api/v2 only — the external LOS/CLS integration surface (every endpoint
// in the Integration module lives under one of these two prefixes, policy "Integration"). Plain
// "/api" would also have logged the SPA's own traffic (/api/workflows/..., /api/sla/...,
// /api/fee-structures, etc. — none of those are versioned), which isn't what this was for.
//
// 401/403 responses on these routes are logged on purpose — an expired/rotated client secret or a
// missing scope is exactly the integration incident this exists to diagnose; suppressing them would
// hide it. (An IHttpLoggingInterceptor can't suppress them anyway: with CombineLogs, request-phase
// fields are already committed before OnResponseAsync sees the status code, and this middleware has
// to sit before UseAuthentication/UseAuthorization in our pipeline, so OnRequestAsync never knows
// the eventual outcome either.) Volume risk is low — these routes sit behind the bank's F5 on an
// internal network, and the body cap is 32KB per side (request, response — see
// RequestBodyLogLimit/ResponseBodyLogLimit below), so a combined row can hold up to ~64KB of body
// text, not 32KB.
app.UseWhen(
    ctx => ctx.Request.Path.StartsWithSegments("/api/v1") || ctx.Request.Path.StartsWithSegments("/api/v2"),
    b => b.UseHttpLogging());

app.UseExceptionHandler(options => { });

// Add health check endpoints. Anonymous ones use the shared writer with status and timings only;
// /health/details adds version, node and error text and is gated (localhost or LOGS_VIEW). /health/live stays a bare 200. /health/ready is the endpoint intended for the F5 pool monitor (the bank's network team must configure an HTTP(S) monitor GET /health/ready expecting 200) and is what Deploy-App.ps1 polls.
app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = HealthResponseWriter.WriteAsync })
    .AllowAnonymous();

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false
}).AllowAnonymous();

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = HealthResponseWriter.WriteAsync
}).AllowAnonymous();

// External-dependency probes (LDAP / SMTP / SFTP) only. Lets ops poll the integration links
// without the DB/cache/bus noise — and keeps them out of /health/ready (LB rotation).
app.MapHealthChecks("/health/external", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("external"),
    ResponseWriter = HealthResponseWriter.WriteAsync
}).AllowAnonymous();

// All checks plus version, node name, descriptions and exception messages (they name hosts): localhost or LOGS_VIEW.
app.MapHealthChecks("/health/details", new HealthCheckOptions
{
    ResponseWriter = HealthResponseWriter.WriteDetailedAsync
}).RequireAuthorization("HealthDetails");

// Self-contained dashboard; it reads the endpoints above, so it carries no data of its own.
app.MapHealthUi();

// IIS Manager > Browse opens "/", which nothing else maps. Temporary (302) redirect so it can point elsewhere later.
app.MapGet("/", (HttpContext c) => Results.Redirect($"{c.Request.PathBase}/health/ui"))
    .AllowAnonymous()
    .ExcludeFromDescription();

// Must stay above UseRouting: registered at UseHangfire's position (below) this middleware never runs
// — verified with probe headers on a clean build, twice. It only adjusts framing headers on /hangfire
// responses; the dashboard endpoint itself is still mapped by UseHangfire().
app.UseHangfireDashboardFraming();

// CSRF / cross-site WebSocket check for cookie sessions. Before routing, so a rejected request never
// reaches an endpoint, and after UseCors, which has already answered the preflights.
app.UseCsrfProtection();

app.UseRouting();
app.UseAuthentication();
app.UseMustChangePasswordGate();
app.UseAuthorization();
app.MapRazorPages();
app.MapControllers();
app.MapCarter();

app
    .UseRequestModule()
    .UseAuthModule()
    .UseNotificationModule()
    .UseParameterModule()
    .UseDocumentModule()
    .UseWorkflowModule()
    .UseCollateralModule()
    .UseAppraisalModule()
    .UseIntegrationModule()
    .UseCommonModule()
    .UseReportingModule();

app.UseHangfire();

// Recurring jobs are registered per-module inside each UseXModule() (see UseModuleRecurringJobs<T>),
// each reading its own {schema}.JobSchedules table. Nothing to register centrally here.

await app.RunAsync();

public partial class Program
{
}