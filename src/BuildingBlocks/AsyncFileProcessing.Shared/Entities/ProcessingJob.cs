using AsyncFileProcessing.Shared.Enums;

namespace AsyncFileProcessing.Shared.Entities;

public class ProcessingJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid FileId { get; set; }
    public FileRecord File { get; set; } = null!;

    public ProcessingType ProcessingType { get; set; }
    public string? OptionsJson { get; set; }

    public JobStatus Status { get; set; } = JobStatus.Pending;

    public string? ResultPath { get; set; }
    public string? ResultFileName { get; set; }
    public string? ResultContentType { get; set; }
    public long? ResultSizeBytes { get; set; }

    public string? ErrorMessage { get; set; }
    public int RetryCount { get; set; }
    public int MaxRetries { get; set; } = 3;

    // Outbox tracking: ensures jobs survive temporary RabbitMQ outages.
    public bool IsPublished { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }

    public string CorrelationId { get; set; } = Guid.NewGuid().ToString("N");

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
