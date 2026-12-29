using AsyncFileProcessing.Shared.Contracts;
using AsyncFileProcessing.Shared.Entities;
using AsyncFileProcessing.Shared.Enums;
using AsyncFileProcessing.Shared.Persistence;
using AsyncFileProcessing.Shared.Storage;
using FileApi.Middleware;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FileApi.Endpoints;

public static class FileEndpoints
{
    public static IEndpointRouteBuilder MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/files").WithTags("Files");

        group.MapPost("/", UploadFileAsync)
            .DisableAntiforgery()
            .WithName("UploadFile")
            .WithSummary("Upload/register a file to be processed asynchronously")
            .Produces<FileResponse>(StatusCodes.Status201Created)
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest);

        group.MapGet("/", ListFilesAsync)
            .WithName("ListFiles")
            .WithSummary("List uploaded files")
            .Produces<IReadOnlyList<FileResponse>>();

        group.MapGet("/{id:guid}", GetFileByIdAsync)
            .WithName("GetFileById")
            .WithSummary("Get uploaded file metadata and associated jobs")
            .Produces<object>()
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/result", DownloadFileResultAsync)
            .WithName("DownloadFileResult")
            .WithSummary("Download the processed result file (latest completed job or specific ?jobId=)")
            .Produces(StatusCodes.Status200OK)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ErrorResponse>(StatusCodes.Status409Conflict);

        return app;
    }

    private static async Task<IResult> UploadFileAsync(
        HttpRequest request,
        AppDbContext db,
        IOptions<StorageOptions> storageOptions,
        ILoggerFactory loggerFactory,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("FileEndpoints");
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(httpContext);
        var storage = storageOptions.Value;

        if (!request.HasFormContentType)
        {
            return Results.BadRequest(new ErrorResponse(
                "Invalid content type",
                "Expected multipart/form-data with a 'file' field.",
                correlationId));
        }

        var form = await request.ReadFormAsync(cancellationToken);
        var formFile = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();

        if (formFile is null || formFile.Length == 0)
        {
            return Results.BadRequest(new ErrorResponse(
                "Missing file",
                "Please upload a non-empty file using form field 'file'.",
                correlationId));
        }

        if (formFile.Length > storage.MaxUploadSizeBytes)
        {
            return Results.BadRequest(new ErrorResponse(
                "File too large",
                $"Maximum allowed upload size is {storage.MaxUploadSizeBytes} bytes.",
                correlationId));
        }

        storage.EnsureDirectories();

        var fileId = Guid.NewGuid();
        var originalName = StorageOptions.SanitizeFileName(formFile.FileName);
        var storedName = $"{fileId:N}_{originalName}";
        var relativePath = Path.Combine(storage.UploadsFolder, storedName).Replace('\\', '/');
        var fullPath = storage.ResolveFullPath(relativePath);

        await using (var targetStream = File.Create(fullPath))
        {
            await formFile.CopyToAsync(targetStream, cancellationToken);
        }

        var record = new FileRecord
        {
            Id = fileId,
            OriginalFileName = formFile.FileName,
            StoredFileName = storedName,
            ContentType = string.IsNullOrWhiteSpace(formFile.ContentType)
                ? "application/octet-stream"
                : formFile.ContentType,
            SizeBytes = formFile.Length,
            StoragePath = relativePath,
            CreatedAt = DateTimeOffset.UtcNow
        };

        db.Files.Add(record);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Uploaded file {FileId} ({FileName}, {SizeBytes} bytes) to {Path} [CorrelationId={CorrelationId}]",
            record.Id, record.OriginalFileName, record.SizeBytes, relativePath, correlationId);

        var response = new FileResponse(
            record.Id,
            record.OriginalFileName,
            record.ContentType,
            record.SizeBytes,
            record.StoragePath,
            record.CreatedAt);

        return Results.Created($"/files/{record.Id}", response);
    }

    private static async Task<IResult> ListFilesAsync(
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        var files = await db.Files
            .AsNoTracking()
            .OrderByDescending(f => f.CreatedAt)
            .Select(f => new FileResponse(
                f.Id,
                f.OriginalFileName,
                f.ContentType,
                f.SizeBytes,
                f.StoragePath,
                f.CreatedAt,
                f.Jobs.Any(j => j.Status == JobStatus.Completed) ? $"/files/{f.Id}/result" : null))
            .ToListAsync(cancellationToken);

        return Results.Ok(files);
    }

    private static async Task<IResult> GetFileByIdAsync(
        Guid id,
        AppDbContext db,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var file = await db.Files
            .AsNoTracking()
            .Include(f => f.Jobs)
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (file is null)
        {
            return Results.NotFound(new ErrorResponse(
                "File not found",
                $"No file exists with id '{id}'.",
                CorrelationIdMiddleware.GetCorrelationId(httpContext)));
        }

        var jobs = file.Jobs
            .OrderByDescending(j => j.CreatedAt)
            .Select(j => JobEndpoints.MapToResponse(j, file.OriginalFileName))
            .ToList();

        return Results.Ok(new
        {
            file.Id,
            file.OriginalFileName,
            file.ContentType,
            file.SizeBytes,
            file.StoragePath,
            file.CreatedAt,
            LatestResultUrl = jobs.Any(j => j.Status == JobStatus.Completed.ToString())
                ? $"/files/{file.Id}/result"
                : null,
            Jobs = jobs
        });
    }

    private static async Task<IResult> DownloadFileResultAsync(
        Guid id,
        Guid? jobId,
        AppDbContext db,
        IOptions<StorageOptions> storageOptions,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(httpContext);

        var file = await db.Files
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (file is null)
        {
            return Results.NotFound(new ErrorResponse(
                "File not found",
                $"No file exists with id '{id}'.",
                correlationId));
        }

        ProcessingJob? job;
        if (jobId.HasValue)
        {
            job = await db.Jobs
                .AsNoTracking()
                .FirstOrDefaultAsync(j => j.Id == jobId.Value && j.FileId == id, cancellationToken);
        }
        else
        {
            job = await db.Jobs
                .AsNoTracking()
                .Where(j => j.FileId == id && j.Status == JobStatus.Completed)
                .OrderByDescending(j => j.CompletedAt ?? j.UpdatedAt)
                .FirstOrDefaultAsync(cancellationToken);

            if (job is null)
            {
                var latestJob = await db.Jobs
                    .AsNoTracking()
                    .Where(j => j.FileId == id)
                    .OrderByDescending(j => j.CreatedAt)
                    .FirstOrDefaultAsync(cancellationToken);

                if (latestJob is not null)
                {
                    return Results.Conflict(new ErrorResponse(
                        "Result not ready",
                        $"Latest job '{latestJob.Id}' is currently '{latestJob.Status}'.",
                        correlationId));
                }
            }
        }

        if (job is null)
        {
            return Results.NotFound(new ErrorResponse(
                "Job not found",
                jobId.HasValue
                    ? $"No job '{jobId}' found for file '{id}'."
                    : $"No processing job exists for file '{id}'.",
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
}
