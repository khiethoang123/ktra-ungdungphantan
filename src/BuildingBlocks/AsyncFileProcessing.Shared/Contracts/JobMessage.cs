using AsyncFileProcessing.Shared.Enums;

namespace AsyncFileProcessing.Shared.Contracts;

public record JobMessage(
    Guid JobId,
    Guid FileId,
    ProcessingType ProcessingType,
    string? OptionsJson,
    string CorrelationId,
    int Attempt,
    DateTimeOffset CreatedAt);
