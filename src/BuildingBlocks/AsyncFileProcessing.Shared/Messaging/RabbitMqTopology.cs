using RabbitMQ.Client;

namespace AsyncFileProcessing.Shared.Messaging;

public static class RabbitMqTopology
{
    public static ConnectionFactory CreateConnectionFactory(RabbitMqOptions options, string clientName)
    {
        return new ConnectionFactory
        {
            HostName = options.Host,
            Port = options.Port,
            UserName = options.UserName,
            Password = options.Password,
            VirtualHost = options.VirtualHost,
            ClientProvidedName = clientName,
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
            RequestedConnectionTimeout = TimeSpan.FromSeconds(10)
        };
    }

    public static async Task DeclareAsync(
        IChannel channel,
        RabbitMqOptions options,
        CancellationToken cancellationToken = default)
    {
        // Main exchange & queue
        await channel.ExchangeDeclareAsync(
            exchange: options.Exchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            cancellationToken: cancellationToken);

        // Dead-letter exchange & queue
        await channel.ExchangeDeclareAsync(
            exchange: options.DeadLetterExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue: options.DeadLetterQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: options.DeadLetterQueue,
            exchange: options.DeadLetterExchange,
            routingKey: options.DeadLetterRoutingKey,
            cancellationToken: cancellationToken);

        // Main queue routes rejected (requeue=false) messages to DLQ
        var mainQueueArgs = new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = options.DeadLetterExchange,
            ["x-dead-letter-routing-key"] = options.DeadLetterRoutingKey
        };

        await channel.QueueDeclareAsync(
            queue: options.Queue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: mainQueueArgs,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: options.Queue,
            exchange: options.Exchange,
            routingKey: options.RoutingKey,
            cancellationToken: cancellationToken);

        // Retry exchange & TTL queue that dead-letters back to the main exchange
        await channel.ExchangeDeclareAsync(
            exchange: options.RetryExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            cancellationToken: cancellationToken);

        var retryQueueArgs = new Dictionary<string, object?>
        {
            ["x-message-ttl"] = options.RetryDelayMs,
            ["x-dead-letter-exchange"] = options.Exchange,
            ["x-dead-letter-routing-key"] = options.RoutingKey
        };

        await channel.QueueDeclareAsync(
            queue: options.RetryQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: retryQueueArgs,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: options.RetryQueue,
            exchange: options.RetryExchange,
            routingKey: options.RetryRoutingKey,
            cancellationToken: cancellationToken);
    }
}
