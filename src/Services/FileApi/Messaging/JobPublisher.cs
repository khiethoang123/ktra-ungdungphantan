using System.Text;
using System.Text.Json;
using AsyncFileProcessing.Shared.Contracts;
using AsyncFileProcessing.Shared.Messaging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace FileApi.Messaging;

public interface IJobPublisher
{
    bool IsConnected { get; }
    Task PublishAsync(JobMessage message, CancellationToken cancellationToken = default);
    Task<bool> CheckConnectivityAsync(CancellationToken cancellationToken = default);
}

public sealed class JobPublisher : IJobPublisher, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly RabbitMqOptions _options;
    private readonly ILogger<JobPublisher> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private IConnection? _connection;
    private IChannel? _channel;

    public JobPublisher(IOptions<RabbitMqOptions> options, ILogger<JobPublisher> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public bool IsConnected => _connection is { IsOpen: true } && _channel is { IsOpen: true };

    public async Task PublishAsync(JobMessage message, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            await EnsureConnectedLockedAsync(cancellationToken);

            var payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
            var properties = new BasicProperties
            {
                Persistent = true,
                ContentType = "application/json",
                MessageId = message.JobId.ToString(),
                CorrelationId = message.CorrelationId,
                Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                Headers = new Dictionary<string, object?>
                {
                    ["x-correlation-id"] = Encoding.UTF8.GetBytes(message.CorrelationId),
                    ["x-processing-type"] = Encoding.UTF8.GetBytes(message.ProcessingType.ToString()),
                    ["x-attempt"] = message.Attempt
                }
            };

            await _channel!.BasicPublishAsync(
                exchange: _options.Exchange,
                routingKey: _options.RoutingKey,
                mandatory: false,
                basicProperties: properties,
                body: payload,
                cancellationToken: cancellationToken);

            _logger.LogInformation(
                "Published job {JobId} ({ProcessingType}) to RabbitMQ exchange {Exchange} [CorrelationId={CorrelationId}]",
                message.JobId,
                message.ProcessingType,
                _options.Exchange,
                message.CorrelationId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to publish job {JobId} to RabbitMQ. Resetting connection.", message.JobId);
            await ResetConnectionLockedAsync();
            throw;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> CheckConnectivityAsync(CancellationToken cancellationToken = default)
    {
        if (IsConnected)
            return true;

        if (!await _lock.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken))
            return IsConnected;

        try
        {
            await EnsureConnectedLockedAsync(cancellationToken);
            return IsConnected;
        }
        catch
        {
            await ResetConnectionLockedAsync();
            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task EnsureConnectedLockedAsync(CancellationToken cancellationToken)
    {
        if (IsConnected)
            return;

        await ResetConnectionLockedAsync();

        var factory = RabbitMqTopology.CreateConnectionFactory(_options, "async-file-api-publisher");
        _connection = await factory.CreateConnectionAsync(cancellationToken);
        _channel = await _connection.CreateChannelAsync(cancellationToken: cancellationToken);
        await RabbitMqTopology.DeclareAsync(_channel, _options, cancellationToken);

        _logger.LogInformation(
            "Connected to RabbitMQ at {Host}:{Port} and declared topology",
            _options.Host,
            _options.Port);
    }

    private async Task ResetConnectionLockedAsync()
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

    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync();
        try
        {
            await ResetConnectionLockedAsync();
        }
        finally
        {
            _lock.Release();
            _lock.Dispose();
        }
    }
}
