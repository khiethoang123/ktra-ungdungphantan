using AsyncFileProcessing.Shared.Enums;

namespace ProcessingWorker.Processors;

public sealed record ProcessingContext(
    Guid JobId,
    string SourceFullPath,
    string OriginalFileName,
    string? SourceContentType,
    string? OptionsJson,
    string ResultsRootPath,
    string ResultsFolder);

public sealed record ProcessingResult(
    string RelativeResultPath,
    string ResultFileName,
    string ContentType,
    long SizeBytes);

public sealed class PermanentProcessingException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public interface IFileProcessor
{
    ProcessingType Type { get; }
    Task<ProcessingResult> ProcessAsync(ProcessingContext context, CancellationToken cancellationToken);
}
