using System.Text.Json;

namespace AsyncFileProcessing.Shared.Contracts;

public record CreateJobRequest(
    Guid FileId,
    string ProcessingType,
    JsonElement? Options = null);

public record FileResponse(
    Guid Id,
    string OriginalFileName,
    string ContentType,
    long SizeBytes,
    string StoragePath,
    DateTimeOffset CreatedAt,
    string? LatestResultUrl = null);

public record JobResponse(
    Guid Id,
    Guid FileId,
    string OriginalFileName,
    string ProcessingType,
    string Status,
    string? OptionsJson,
    string? ResultFileName,
    string? ResultContentType,
    long? ResultSizeBytes,
    string? ErrorMessage,
    int RetryCount,
    int MaxRetries,
    bool IsPublished,
    string CorrelationId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string? ResultDownloadUrl);

public record PagedResponse<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount);

public record ErrorResponse(
    string Error,
    string? Detail = null,
    string? CorrelationId = null);
