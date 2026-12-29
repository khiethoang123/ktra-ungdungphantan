using System.Text;
using System.Text.Json;
using AsyncFileProcessing.Shared.Contracts;
using AsyncFileProcessing.Shared.Enums;
using AsyncFileProcessing.Shared.Messaging;
using AsyncFileProcessing.Shared.Persistence;
using AsyncFileProcessing.Shared.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProcessingWorker.Processors;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace ProcessingWorker;

public sealed class Worker : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RabbitMqOptions _rabbitOptions;
    private readonly StorageOptions _storageOptions;
    private readonly IReadOnlyDictionary<ProcessingType, IFileProcessor> _processors;
    private readonly ILogger<Worker> _logger;

    private IConnection? _connection;
    private IChannel? _channel;
    private readonly SemaphoreSlim _publishLock = new(1, 1);

    public bool IsConnected => _connection is { IsOpen: true } && _channel is { IsOpen: true };

    public Worker(
        IServiceScopeFactory scopeFactory,
        IOptions<RabbitMqOptions> rabbitOptions,
        IOptions<StorageOptions> storageOptions,
        IEnumerable<IFileProcessor> processors,
        ILogger<Worker> logger)
    {
        _scopeFactory = scopeFactory;
        _rabbitOptions = rabbitOptions.Value;
        _storageOptions = storageOptions.Value;
        _processors = processors.ToDictionary(p => p.Type);
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _storageOptions.EnsureDirectories();
        _logger.LogInformation(
            "ProcessingWorker starting. RabbitMQ={Host}:{Port}, Queue={Queue}, MaxRetries={MaxRetries}",
            _rabbitOptions.Host, _rabbitOptions.Port, _rabbitOptions.Queue, _rabbitOptions.MaxRetries);

        var attempt = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConnectAndConsumeAsync(stoppingToken);
                attempt = 0;

                // Keep running until connection drops or cancellation is requested
                while (!stoppingToken.IsCancellationRequested && IsConnected)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }

                if (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning("RabbitMQ connection lost in ProcessingWorker. Reconnecting...");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                attempt++;
                var delaySeconds = Math.Min(2 * attempt, 15);
                _logger.LogWarning(
                    ex,
                    "Unable to connect/consume from RabbitMQ (attempt {Attempt}). Retrying in {Delay}s...",
                    attempt, delaySeconds);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                await CloseConnectionAsync();
            }
        }

        _logger.LogInformation("ProcessingWorker stopped");
    }

    private async Task ConnectAndConsumeAsync(CancellationToken cancellationToken)
    {
        var factory = RabbitMqTopology.CreateConnectionFactory(_rabbitOptions, "async-processing-worker");
        _connection = await factory.CreateConnectionAsync(cancellationToken);
        _channel = await _connection.CreateChannelAsync(cancellationToken: cancellationToken);

        await RabbitMqTopology.DeclareAsync(_channel, _rabbitOptions, cancellationToken);
        await _channel.BasicQosAsync(prefetchSize: 0, prefetchCount: _rabbitOptions.PrefetchCount, global: false, cancellationToken: cancellationToken);

        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += async (_, ea) => await HandleMessageAsync(ea, cancellationToken);

        await _channel.BasicConsumeAsync(
            queue: _rabbitOptions.Queue,
            autoAck: false,
            consumer: consumer,
            cancellationToken: cancellationToken);

        _logger.LogInformation("Subscribed to RabbitMQ queue '{Queue}' successfully", _rabbitOptions.Queue);
    }

    private async Task HandleMessageAsync(BasicDeliverEventArgs ea, CancellationToken cancellationToken)
    {
        var correlationId = ea.BasicProperties.CorrelationId ?? Guid.NewGuid().ToString("N");
        JobMessage? message;

        try
        {
            message = JsonSerializer.Deserialize<JobMessage>(ea.Body.Span, JsonOptions);
            if (message is null)
                throw new InvalidOperationException("Message payload deserialized to null.");
            correlationId = message.CorrelationId;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Malformed job message received. Sending directly to DLQ.");
            await SafeNackToDlqAsync(ea.DeliveryTag, cancellationToken);
            return;
        }

        using var logScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = correlationId,
            ["JobId"] = message.JobId,
            ["FileId"] = message.FileId,
            ["ProcessingType"] = message.ProcessingType.ToString()
        });

        _logger.LogInformation(
            "Received job {JobId} ({ProcessingType}, attempt {Attempt}) [CorrelationId={CorrelationId}]",
            message.JobId, message.ProcessingType, message.Attempt, correlationId);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var job = await db.Jobs
            .Include(j => j.File)
            .FirstOrDefaultAsync(j => j.Id == message.JobId, cancellationToken);

        if (job is null)
        {
            _logger.LogWarning("Job {JobId} not found in database; acknowledging message.", message.JobId);
            await SafeAckAsync(ea.DeliveryTag, cancellationToken);
            return;
        }

        // Idempotent consumer check: skip duplicate delivery for already completed jobs.
        if (job.Status == JobStatus.Completed)
        {
            _logger.LogInformation("Job {JobId} already Completed; skipping duplicate message (idempotent ACK).", job.Id);
            await SafeAckAsync(ea.DeliveryTag, cancellationToken);
            return;
        }

        try
        {
            job.Status = JobStatus.Processing;
            job.StartedAt ??= DateTimeOffset.UtcNow;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            job.ErrorMessage = null;
            await db.SaveChangesAsync(cancellationToken);

            if (!_processors.TryGetValue(job.ProcessingType, out var processor))
                throw new PermanentProcessingException($"No processor registered for type '{job.ProcessingType}'.");

            var sourceFullPath = _storageOptions.ResolveFullPath(job.File.StoragePath);
            var context = new ProcessingContext(
                JobId: job.Id,
                SourceFullPath: sourceFullPath,
                OriginalFileName: job.File.OriginalFileName,
                SourceContentType: job.File.ContentType,
                OptionsJson: job.OptionsJson,
                ResultsRootPath: _storageOptions.ResultsPath,
                ResultsFolder: _storageOptions.ResultsFolder);

            var result = await processor.ProcessAsync(context, cancellationToken);

            job.Status = JobStatus.Completed;
            job.ResultPath = result.RelativeResultPath;
            job.ResultFileName = result.ResultFileName;
            job.ResultContentType = result.ContentType;
            job.ResultSizeBytes = result.SizeBytes;
            job.ErrorMessage = null;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Completed job {JobId} -> {ResultFileName} ({SizeBytes} bytes) [CorrelationId={CorrelationId}]",
                job.Id, result.ResultFileName, result.SizeBytes, correlationId);

            await SafeAckAsync(ea.DeliveryTag, cancellationToken);
        }
        catch (PermanentProcessingException ex)
        {
            _logger.LogError(ex, "Permanent failure processing job {JobId}. Moving to DLQ.", job.Id);
            job.Status = JobStatus.Failed;
            job.ErrorMessage = Truncate(ex.Message, 1900);
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(cancellationToken);

            await SafeNackToDlqAsync(ea.DeliveryTag, cancellationToken);
        }
        catch (Exception ex)
        {
            job.RetryCount++;
            job.ErrorMessage = Truncate(ex.Message, 1900);
            job.UpdatedAt = DateTimeOffset.UtcNow;

            if (job.RetryCount <= job.MaxRetries)
            {
                job.Status = JobStatus.Pending;
                await db.SaveChangesAsync(cancellationToken);

                _logger.LogWarning(
                    ex,
                    "Transient error on job {JobId}. Scheduling retry {RetryCount}/{MaxRetries} after {DelayMs}ms.",
                    job.Id, job.RetryCount, job.MaxRetries, _rabbitOptions.RetryDelayMs);

                var retryMessage = message with { Attempt = job.RetryCount + 1 };
                var publishedRetry = await SafePublishRetryAsync(retryMessage, cancellationToken);
                if (publishedRetry)
                    await SafeAckAsync(ea.DeliveryTag, cancellationToken);
                else
                    await SafeNackRequeueAsync(ea.DeliveryTag, cancellationToken);
            }
            else
            {
                job.Status = JobStatus.Failed;
                job.CompletedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(cancellationToken);

                _logger.LogError(
                    ex,
                    "Job {JobId} exceeded max retries ({MaxRetries}). Moving to DLQ.",
                    job.Id, job.MaxRetries);

                await SafeNackToDlqAsync(ea.DeliveryTag, cancellationToken);
            }
        }
    }

    private async Task<bool> SafePublishRetryAsync(JobMessage message, CancellationToken cancellationToken)
    {
        if (_channel is not { IsOpen: true })
            return false;

        await _publishLock.WaitAsync(cancellationToken);
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
            var props = new BasicProperties
            {
                Persistent = true,
                ContentType = "application/json",
                MessageId = message.JobId.ToString(),
                CorrelationId = message.CorrelationId,
                Headers = new Dictionary<string, object?>
                {
                    ["x-correlation-id"] = Encoding.UTF8.GetBytes(message.CorrelationId),
                    ["x-attempt"] = message.Attempt
                }
            };

            await _channel.BasicPublishAsync(
                exchange: _rabbitOptions.RetryExchange,
                routingKey: _rabbitOptions.RetryRoutingKey,
                mandatory: false,
                basicProperties: props,
                body: payload,
                cancellationToken: cancellationToken);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to publish retry message for job {JobId}", message.JobId);
            return false;
        }
        finally
        {
            _publishLock.Release();
        }
    }

    private async Task SafeAckAsync(ulong deliveryTag, CancellationToken cancellationToken)
    {
        if (_channel is not { IsOpen: true })
            return;

        await _publishLock.WaitAsync(cancellationToken);
        try { await _channel.BasicAckAsync(deliveryTag, multiple: false, cancellationToken); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to ACK deliveryTag {DeliveryTag}", deliveryTag); }
        finally { _publishLock.Release(); }
    }

    private async Task SafeNackToDlqAsync(ulong deliveryTag, CancellationToken cancellationToken)
    {
        if (_channel is not { IsOpen: true })
            return;

        await _publishLock.WaitAsync(cancellationToken);
        try { await _channel.BasicNackAsync(deliveryTag, multiple: false, requeue: false, cancellationToken); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to NACK->DLQ deliveryTag {DeliveryTag}", deliveryTag); }
        finally { _publishLock.Release(); }
    }

    private async Task SafeNackRequeueAsync(ulong deliveryTag, CancellationToken cancellationToken)
    {
        if (_channel is not { IsOpen: true })
            return;

        await _publishLock.WaitAsync(cancellationToken);
        try { await _channel.BasicNackAsync(deliveryTag, multiple: false, requeue: true, cancellationToken); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to NACK->requeue deliveryTag {DeliveryTag}", deliveryTag); }
        finally { _publishLock.Release(); }
    }

    private async Task CloseConnectionAsync()
    {
        if (_channel is not null)
        {
            try { await _channel.DisposeAsync(); } catch { /* ignore */ }
            _channel = null;
        }

        if (_connection is not null)
        {
            try { await _connection.DisposeAsync(); } catch { /* ignore */ }
            _connection = null;
        }
    }

    public override void Dispose()
    {
        _publishLock.Dispose();
        base.Dispose();
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];
}
