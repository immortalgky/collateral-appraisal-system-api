using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Request.Application.Configurations;
using Request.Application.Services;
using Request.Domain.RequestComments;
using Request.Domain.RequestTitles;
using Request.Infrastructure;
using Request.Infrastructure.Repositories;
using Request.Infrastructure.Seed;
using Shared.Data.Interceptors;
using Shared.Scheduling;
using Request.Scheduling;

namespace Request;

public static class RequestModule
{
    public static IServiceCollection AddRequestModule(this IServiceCollection services, IConfiguration configuration)
    {
        // Configure Mapster mappings
        MappingConfiguration.ConfigureMappings();

        // Aggregate repositories (DDD structure)
        // Request aggregate manages RequestDocument as child entity
        services.AddScoped<IRequestRepository, RequestRepository>();

        // RequestTitle is now a separate aggregate
        services.AddScoped<IRequestTitleRepository, RequestTitleRepository>();
        services.AddScoped<IRepository<RequestTitle, Guid>, RequestTitleRepository>();

        services.AddScoped<IRequestCommentRepository, RequestCommentRepository>();
        services.AddScoped<IRepository<RequestComment, Guid>, RequestCommentRepository>();

        services.AddScoped<IAppraisalNumberGenerator, AppraisalNumberGenerator>();
        services.AddScoped<IReappraisalGroupNumberGenerator, ReappraisalGroupNumberGenerator>();
        services.AddScoped<IRequestSyncService, RequestSyncService>();

        // Bulk title import (Excel upload / paste from Excel) — stateless, parses and validates only.
        services.AddScoped<Request.Application.Features.RequestTitles.ImportTitles.TitleImportValidator>();

        // Deed OCR preview: one engine for the process (ONNX sessions are thread-safe and costly to build);
        // the models load on the first request, not at start-up.
        services.AddSingleton(_ => new Request.Infrastructure.Ocr.OcrEngine());

        // How many OCR requests may run at once; the rest queue (and give up after 2 minutes). Depends on the server's cores.
        services.AddSingleton(new Request.Infrastructure.Ocr.OcrGate(configuration.GetValue("Ocr:MaxConcurrent", 2)));
        services.AddScoped<
            Request.Contracts.RequestDocuments.IRequestDocumentAttacher,
            Request.Application.Services.RequestDocumentAttacher>();

        // Infrastructure services
        services.AddScoped<ISaveChangesInterceptor, AuditableEntityInterceptor>();
        services.AddScoped<ISaveChangesInterceptor, DispatchDomainEventInterceptor>();

        services.AddDbContext<RequestDbContext>((sp, options) =>
        {
            options.AddInterceptors(sp.GetServices<ISaveChangesInterceptor>());
            options.UseSqlServer(configuration.GetConnectionString("Database"), sqlOptions =>
            {
                sqlOptions.MigrationsAssembly(typeof(RequestDbContext).Assembly.GetName().Name);
                sqlOptions.MigrationsHistoryTable("__EFMigrationsHistory", "request");
            });
        });

        services.AddScoped<IRequestUnitOfWork>(sp =>
            new RequestUnitOfWork(sp.GetRequiredService<RequestDbContext>(), sp));

        services.AddScoped<IDataSeeder<RequestDbContext>, RequestDataSeed>();

        // Add other services, handlers, etc.
        services.AddTransient<ICreateRequestService, CreateRequestService>();
        services.AddScoped<IRequestDocumentValidator, RequestDocumentValidator>();

        return services;
    }

    public static IApplicationBuilder UseRequestModule(this IApplicationBuilder app)
    {
        app.UseDataSeeding<RequestDbContext>();
        app.UseModuleRecurringJobs<RequestDbContext>(RequestRecurringJobs.All);

        return app;
    }
}