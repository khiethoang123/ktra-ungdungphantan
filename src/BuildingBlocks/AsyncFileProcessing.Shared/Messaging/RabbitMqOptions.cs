namespace AsyncFileProcessing.Shared.Messaging;

public class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string UserName { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";

    public string Exchange { get; set; } = "file.jobs.exchange";
    public string Queue { get; set; } = "file.jobs.queue";
    public string RoutingKey { get; set; } = "file.jobs.process";

    public string RetryExchange { get; set; } = "file.jobs.retry.exchange";
    public string RetryQueue { get; set; } = "file.jobs.retry.queue";
    public string RetryRoutingKey { get; set; } = "file.jobs.retry";
    public int RetryDelayMs { get; set; } = 5000;

    public string DeadLetterExchange { get; set; } = "file.jobs.dlx";
    public string DeadLetterQueue { get; set; } = "file.jobs.dlq";
    public string DeadLetterRoutingKey { get; set; } = "file.jobs.dead";

    public ushort PrefetchCount { get; set; } = 1;
    public int MaxRetries { get; set; } = 3;
}
