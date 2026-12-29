using System.Text.Json;
using AsyncFileProcessing.Shared.Enums;
using AsyncFileProcessing.Shared.Storage;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;

namespace ProcessingWorker.Processors;

public sealed class ThumbnailProcessor : IFileProcessor
{
    public ProcessingType Type => ProcessingType.Thumbnail;

    public async Task<ProcessingResult> ProcessAsync(ProcessingContext context, CancellationToken cancellationToken)
    {
        if (!File.Exists(context.SourceFullPath))
            throw new PermanentProcessingException($"Source file not found: {context.SourceFullPath}");

        var (width, height, format) = ParseOptions(context.OptionsJson);
        Directory.CreateDirectory(context.ResultsRootPath);

        var safeBaseName = Path.GetFileNameWithoutExtension(StorageOptions.SanitizeFileName(context.OriginalFileName));
        var (extension, contentType) = format switch
        {
            "jpg" or "jpeg" => ("jpg", "image/jpeg"),
            "webp" => ("webp", "image/webp"),
            _ => ("png", "image/png")
        };

        var resultFileName = $"{safeBaseName}_thumb_{width}x{height}.{extension}";
        var storedResultName = $"{context.JobId:N}_thumb.{extension}";
        var fullResultPath = Path.Combine(context.ResultsRootPath, storedResultName);
        var relativePath = Path.Combine(context.ResultsFolder, storedResultName).Replace('\\', '/');

        try
        {
            using var image = await Image.LoadAsync(context.SourceFullPath, cancellationToken);
            image.Mutate(x => x.Resize(new ResizeOptions
            {
                Size = new Size(width, height),
                Mode = ResizeMode.Max
            }));

            switch (extension)
            {
                case "jpg":
                    await image.SaveAsync(fullResultPath, new JpegEncoder { Quality = 82 }, cancellationToken);
                    break;
                case "webp":
                    await image.SaveAsync(fullResultPath, new WebpEncoder { Quality = 82 }, cancellationToken);
                    break;
                default:
                    await image.SaveAsync(fullResultPath, new PngEncoder(), cancellationToken);
                    break;
            }
        }
        catch (UnknownImageFormatException ex)
        {
            throw new PermanentProcessingException(
                $"File '{context.OriginalFileName}' is not a supported image format for thumbnail generation.", ex);
        }
        catch (InvalidImageContentException ex)
        {
            throw new PermanentProcessingException(
                $"File '{context.OriginalFileName}' has corrupted or invalid image content.", ex);
        }

        var size = new FileInfo(fullResultPath).Length;
        return new ProcessingResult(relativePath, resultFileName, contentType, size);
    }

    private static (int Width, int Height, string Format) ParseOptions(string? optionsJson)
    {
        var width = 256;
        var height = 256;
        var format = "png";

        if (string.IsNullOrWhiteSpace(optionsJson))
            return (width, height, format);

        try
        {
            using var doc = JsonDocument.Parse(optionsJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("width", out var w) && w.TryGetInt32(out var wi))
                width = Math.Clamp(wi, 32, 2048);

            if (root.TryGetProperty("height", out var h) && h.TryGetInt32(out var hi))
                height = Math.Clamp(hi, 32, 2048);

            if (root.TryGetProperty("format", out var f) && !string.IsNullOrWhiteSpace(f.GetString()))
                format = f.GetString()!.Trim().ToLowerInvariant();
        }
        catch (JsonException)
        {
            // Keep defaults
        }

        return (width, height, format);
    }
}
