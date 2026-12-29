using System.IO.Compression;
using System.Text.Json;
using AsyncFileProcessing.Shared.Enums;
using AsyncFileProcessing.Shared.Storage;

namespace ProcessingWorker.Processors;

public sealed class CompressProcessor : IFileProcessor
{
    public ProcessingType Type => ProcessingType.Compress;

    public async Task<ProcessingResult> ProcessAsync(ProcessingContext context, CancellationToken cancellationToken)
    {
        if (!File.Exists(context.SourceFullPath))
            throw new PermanentProcessingException($"Source file not found: {context.SourceFullPath}");

        var compressionLevel = ParseCompressionLevel(context.OptionsJson);
        Directory.CreateDirectory(context.ResultsRootPath);

        var safeOriginalName = StorageOptions.SanitizeFileName(context.OriginalFileName);
        var resultFileName = $"{Path.GetFileNameWithoutExtension(safeOriginalName)}_compressed.zip";
        var storedResultName = $"{context.JobId:N}.zip";
        var fullResultPath = Path.Combine(context.ResultsRootPath, storedResultName);
        var relativePath = Path.Combine(context.ResultsFolder, storedResultName).Replace('\\', '/');

        await using (var zipStream = File.Create(fullResultPath))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: false))
        {
            var entry = archive.CreateEntry(safeOriginalName, compressionLevel);
            await using var entryStream = entry.Open();
            await using var sourceStream = File.OpenRead(context.SourceFullPath);
            await sourceStream.CopyToAsync(entryStream, cancellationToken);
        }

        var size = new FileInfo(fullResultPath).Length;
        return new ProcessingResult(relativePath, resultFileName, "application/zip", size);
    }

    private static CompressionLevel ParseCompressionLevel(string? optionsJson)
    {
        if (string.IsNullOrWhiteSpace(optionsJson))
            return CompressionLevel.Optimal;

        try
        {
            using var doc = JsonDocument.Parse(optionsJson);
            if (doc.RootElement.TryGetProperty("level", out var levelProp))
            {
                return levelProp.GetString()?.ToLowerInvariant() switch
                {
                    "fastest" => CompressionLevel.Fastest,
                    "smallest" or "smallestsize" => CompressionLevel.SmallestSize,
                    _ => CompressionLevel.Optimal
                };
            }
        }
        catch (JsonException)
        {
            // Ignore malformed option overrides and use default
        }

        return CompressionLevel.Optimal;
    }
}
