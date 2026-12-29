using System.Text.Json;
using AsyncFileProcessing.Shared.Contracts;
using AsyncFileProcessing.Shared.Entities;
using AsyncFileProcessing.Shared.Enums;
using AsyncFileProcessing.Shared.Messaging;
using AsyncFileProcessing.Shared.Persistence;
using AsyncFileProcessing.Shared.Storage;
using FileApi.Messaging;
using FileApi.Middleware;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FileApi.Endpoints;

public static class JobEndpoints
{
    public static IEndpointRouteBuilder MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/jobs").WithTags("Jobs");

        group.MapPost("/", CreateJobAsync)
            .WithName("CreateJob")
            .WithSummary("Create an asynchronous file processing job and enqueue it to RabbitMQ")
            .Produces<JobResponse>(StatusCodes.Status202Accepted)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound);

        group.MapGet("/", ListJobsAsync)
            .WithName("ListJobs")
            .WithSummary("List processing jobs with optional filters")
            .Produces<PagedResponse<JobResponse>>();

        group.MapGet("/{id:guid}", GetJobByIdAsync)
            .WithName("GetJobById")
            .WithSummary("Get status and metadata of a specific job")
            .Produces<JobResponse>()
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/result", DownloadJobResultAsync)
            .WithName("DownloadJobResult")
            .WithSummary("Download the processed result file by job ID")
            .Produces(StatusCodes.Status200OK)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ErrorResponse>(StatusCodes.Status409Conflict);

        return app;
    }

    private static async Task<IResult> CreateJobAsync(
        CreateJobRequest request,
        AppDbContext db,
        IJobPublisher publisher,
        IOptions<RabbitMqOptions> rabbitOptions,
        ILoggerFactory loggerFactory,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("JobEndpoints");
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(httpContext);

        if (!Enum.TryParse<ProcessingType>(request.ProcessingType, ignoreCase: true, out var processingType))
        {
            return Results.BadRequest(new ErrorResponse(
                "Invalid processingType",
                "Supported values are: compress, thumbnail, convert.",
                correlationId));
        }

        var file = await db.Files
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == request.FileId, cancellationToken);

        if (file is null)
        {
            return Results.NotFound(new ErrorResponse(
                "File not found",
                $"No uploaded file exists with id '{request.FileId}'.",
                correlationId));
        }

        string? optionsJson = null;
        if (request.Options.HasValue && request.Options.Value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            optionsJson = request.Options.Value.GetRawText();
        }

        var job = new ProcessingJob
        {
            Id = Guid.NewGuid(),
            FileId = file.Id,
            ProcessingType = processingType,
            OptionsJson = optionsJson,
            Status = JobStatus.Pending,
            MaxRetries = rabbitOptions.Value.MaxRetries,
            IsPublished = false,
            CorrelationId = correlationId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        db.Jobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);

        var message = new JobMessage(
            JobId: job.Id,
            FileId: job.FileId,
            ProcessingType: job.ProcessingType,
            OptionsJson: job.OptionsJson,
            CorrelationId: job.CorrelationId,
            Attempt: 1,
            CreatedAt: job.CreatedAt);

        try
        {
            await publisher.PublishAsync(message, cancellationToken);
            job.IsPublished = true;
            job.PublishedAt = DateTimeOffset.UtcNow;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // Resilient outbox fallback: job stays Pending & IsPublished=false in DB.
            // OutboxDispatcherService automatically publishes it once RabbitMQ recovers.
            logger.LogWarning(
                ex,
                "RabbitMQ unavailable when creating job {JobId}. Saved as Pending (outbox) for automatic retry. [CorrelationId={CorrelationId}]",
                job.Id,
                correlationId);
        }

        logger.LogInformation(
            "Created job {JobId} for file {FileId} ({ProcessingType}, published={IsPublished}) [CorrelationId={CorrelationId}]",
            job.Id, job.FileId, job.ProcessingType, job.IsPublished, correlationId);

        var response = MapToResponse(job, file.OriginalFileName);
        return Results.Accepted($"/jobs/{job.Id}", response);
    }

    private static async Task<IResult> ListJobsAsync(
        string? status,
        Guid? fileId,
        string? processingType,
        int page = 1,
        int pageSize = 20,
        AppDbContext db = null!,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = db.Jobs
            .AsNoTracking()
            .Include(j => j.File)
            .AsQueryable();

        if (fileId.HasValue)
            query = query.Where(j => j.FileId == fileId.Value);

        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<JobStatus>(status, ignoreCase: true, out var parsedStatus))
            query = query.Where(j => j.Status == parsedStatus);

        if (!string.IsNullOrWhiteSpace(processingType) && Enum.TryParse<ProcessingType>(processingType, ignoreCase: true, out var parsedType))
            query = query.Where(j => j.ProcessingType == parsedType);

        var totalCount = await query.CountAsync(cancellationToken);

        var jobs = await query
            .OrderByDescending(j => j.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var items = jobs.Select(j => MapToResponse(j, j.File.OriginalFileName)).ToList();
        return Results.Ok(new PagedResponse<JobResponse>(items, page, pageSize, totalCount));
    }

    private static async Task<IResult> GetJobByIdAsync(
        Guid id,
        AppDbContext db,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var job = await db.Jobs
            .AsNoTracking()
            .Include(j => j.File)
            .FirstOrDefaultAsync(j => j.Id == id, cancellationToken);

        if (job is null)
        {
            return Results.NotFound(new ErrorResponse(
                "Job not found",
                $"No job exists with id '{id}'.",
                CorrelationIdMiddleware.GetCorrelationId(httpContext)));
        }

        return Results.Ok(MapToResponse(job, job.File.OriginalFileName));
    }

    private static async Task<IResult> DownloadJobResultAsync(
        Guid id,
        AppDbContext db,
        IOptions<StorageOptions> storageOptions,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(httpContext);

        var job = await db.Jobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == id, cancellationToken);

        if (job is null)
        {
            return Results.NotFound(new ErrorResponse(
                "Job not found",
                $"No job exists with id '{id}'.",
                correlationId));
        }

        if (job.Status != JobStatus.Completed || string.IsNullOrWhiteSpace(job.ResultPath))
        {
            return Results.Conflict(new ErrorResponse(
                "Result not ready",
                $"Job '{job.Id}' is currently '{job.Status}'.",
                correlationId));
        }

        var fullPath = storageOptions.Value.ResolveFullPath(job.ResultPath);
        if (!File.Exists(fullPath))
        {
            return Results.NotFound(new ErrorResponse(
                "Result file missing",
                $"Result file for job '{job.Id}' was not found on storage.",
                correlationId));
        }

        var stream = File.OpenRead(fullPath);
        return Results.File(
            stream,
            contentType: job.ResultContentType ?? "application/octet-stream",
            fileDownloadName: job.ResultFileName ?? Path.GetFileName(fullPath),
            enableRangeProcessing: true);
    }

    internal static JobResponse MapToResponse(ProcessingJob job, string originalFileName)
    {
        var downloadUrl = job.Status == JobStatus.Completed
            ? $"/files/{job.FileId}/result?jobId={job.Id}"
            : null;

        return new JobResponse(
            Id: job.Id,
            FileId: job.FileId,
            OriginalFileName: originalFileName,
            ProcessingType: job.ProcessingType.ToString(),
            Status: job.Status.ToString(),
            OptionsJson: job.OptionsJson,
            ResultFileName: job.ResultFileName,
            ResultContentType: job.ResultContentType,
            ResultSizeBytes: job.ResultSizeBytes,
            ErrorMessage: job.ErrorMessage,
            RetryCount: job.RetryCount,
            MaxRetries: job.MaxRetries,
            IsPublished: job.IsPublished,
            CorrelationId: job.CorrelationId,
            CreatedAt: job.CreatedAt,
            UpdatedAt: job.UpdatedAt,
            StartedAt: job.StartedAt,
            CompletedAt: job.CompletedAt,
            ResultDownloadUrl: downloadUrl);
    }
}
