namespace BuildingBlocks.Infrastructure.Messaging;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";
    public const string DefaultExchangeName = "agentic.household.events";

    public string ConnectionString { get; set; } = string.Empty;
    public string ExchangeName { get; set; } = DefaultExchangeName;
    public TimeSpan OutboxPollInterval { get; set; } = TimeSpan.FromMilliseconds(500);
    public int OutboxBatchSize { get; set; } = 50;
}
