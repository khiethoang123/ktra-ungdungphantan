using AsyncFileProcessing.Shared.Contracts;
using AsyncFileProcessing.Shared.Enums;
using AsyncFileProcessing.Shared.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FileApi.Messaging;

/// <summary>
/// Periodically dispatches Pending jobs that have not yet been published to RabbitMQ.
/// Ensures resilience when RabbitMQ is temporarily unavailable during POST /jobs.
/// </summary>
public sealed class OutboxDispatcherService(
    IServiceScopeFactory scopeFactory,
    IJobPublisher publisher,
    ILogger<OutboxDispatcherService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private const int BatchSize = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("OutboxDispatcherService started (poll interval: {Interval}s)", PollInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchPendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "OutboxDispatcherService iteration failed; will retry on next poll");
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        logger.LogInformation("OutboxDispatcherService stopped");
    }

    private async Task DispatchPendingAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var pendingJobs = await db.Jobs
            .Where(j => !j.IsPublished && j.Status == JobStatus.Pending)
            .OrderBy(j => j.CreatedAt)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        if (pendingJobs.Count == 0)
            return;

        logger.LogInformation("OutboxDispatcherService found {Count} unpublished pending job(s)", pendingJobs.Count);

        foreach (var job in pendingJobs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var message = new JobMessage(
                JobId: job.Id,
                FileId: job.FileId,
                ProcessingType: job.ProcessingType,
                OptionsJson: job.OptionsJson,
                CorrelationId: job.CorrelationId,
                Attempt: job.RetryCount + 1,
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
                logger.LogWarning(
                    ex,
                    "Still unable to publish pending job {JobId}; will retry after RabbitMQ recovers",
                    job.Id);
                break; // Broker is likely unreachable; wait for next cycle.
            }
        }
    }
}
