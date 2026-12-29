using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AsyncFileProcessing.Shared.Enums;
using AsyncFileProcessing.Shared.Storage;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;

namespace ProcessingWorker.Processors;

public sealed class ConvertProcessor : IFileProcessor
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tiff", ".tif"
    };

    private static readonly HashSet<string> TargetImageFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "png", "jpg", "jpeg", "webp", "bmp"
    };

    public ProcessingType Type => ProcessingType.Convert;

    public async Task<ProcessingResult> ProcessAsync(ProcessingContext context, CancellationToken cancellationToken)
    {
        if (!File.Exists(context.SourceFullPath))
            throw new PermanentProcessingException($"Source file not found: {context.SourceFullPath}");

        Directory.CreateDirectory(context.ResultsRootPath);

        var sourceExt = Path.GetExtension(context.OriginalFileName).ToLowerInvariant();
        var (targetFormat, mode) = ParseOptions(context.OptionsJson, sourceExt);
        var safeBaseName = Path.GetFileNameWithoutExtension(StorageOptions.SanitizeFileName(context.OriginalFileName));

        if (ImageExtensions.Contains(sourceExt) && TargetImageFormats.Contains(targetFormat))
            return await ConvertImageAsync(context, safeBaseName, targetFormat, cancellationToken);

        if (sourceExt == ".csv" && targetFormat == "json")
            return await ConvertCsvToJsonAsync(context, safeBaseName, cancellationToken);

        if (sourceExt is ".md" or ".markdown" && targetFormat == "html")
            return await ConvertMarkdownToHtmlAsync(context, safeBaseName, cancellationToken);

        if (sourceExt is ".txt" or ".log" or ".md" && targetFormat == "json")
            return await ConvertTextToJsonAsync(context, safeBaseName, cancellationToken);

        if (sourceExt is ".txt" or ".log" && targetFormat == "txt")
            return await TransformTextAsync(context, safeBaseName, mode, cancellationToken);

        throw new PermanentProcessingException(
            $"Unsupported conversion from '{sourceExt}' to '{targetFormat}'. " +
            "Supported: images (png/jpg/webp/bmp/gif -> png/jpg/webp/bmp), .csv -> json, .md -> html, .txt/.log -> json or txt (uppercase/lowercase).");
    }

    private static async Task<ProcessingResult> ConvertImageAsync(
        ProcessingContext context,
        string safeBaseName,
        string targetFormat,
        CancellationToken cancellationToken)
    {
        var (extension, contentType) = targetFormat switch
        {
            "jpg" or "jpeg" => ("jpg", "image/jpeg"),
            "webp" => ("webp", "image/webp"),
            "bmp" => ("bmp", "image/bmp"),
            _ => ("png", "image/png")
        };

        var resultFileName = $"{safeBaseName}_converted.{extension}";
        var storedResultName = $"{context.JobId:N}_converted.{extension}";
        var fullResultPath = Path.Combine(context.ResultsRootPath, storedResultName);
        var relativePath = Path.Combine(context.ResultsFolder, storedResultName).Replace('\\', '/');

        try
        {
            using var image = await Image.LoadAsync(context.SourceFullPath, cancellationToken);
            switch (extension)
            {
                case "jpg":
                    await image.SaveAsync(fullResultPath, new JpegEncoder { Quality = 90 }, cancellationToken);
                    break;
                case "webp":
                    await image.SaveAsync(fullResultPath, new WebpEncoder { Quality = 90 }, cancellationToken);
                    break;
                case "bmp":
                    await image.SaveAsync(fullResultPath, new BmpEncoder(), cancellationToken);
                    break;
                default:
                    await image.SaveAsync(fullResultPath, new PngEncoder(), cancellationToken);
                    break;
            }
        }
        catch (UnknownImageFormatException ex)
        {
            throw new PermanentProcessingException($"Unsupported image content in '{context.OriginalFileName}'.", ex);
        }
        catch (InvalidImageContentException ex)
        {
            throw new PermanentProcessingException($"Corrupted image content in '{context.OriginalFileName}'.", ex);
        }

        return new ProcessingResult(relativePath, resultFileName, contentType, new FileInfo(fullResultPath).Length);
    }

    private static async Task<ProcessingResult> ConvertCsvToJsonAsync(
        ProcessingContext context,
        string safeBaseName,
        CancellationToken cancellationToken)
    {
        var lines = await File.ReadAllLinesAsync(context.SourceFullPath, Encoding.UTF8, cancellationToken);
        var nonEmptyLines = lines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();

        var records = new List<Dictionary<string, string>>();
        if (nonEmptyLines.Count > 0)
        {
            var headers = SplitCsvLine(nonEmptyLines[0]);
            for (var i = 1; i < nonEmptyLines.Count; i++)
            {
                var values = SplitCsvLine(nonEmptyLines[i]);
                var row = new Dictionary<string, string>(StringComparer.Ordinal);
                for (var c = 0; c < headers.Count; c++)
                {
                    var key = string.IsNullOrWhiteSpace(headers[c]) ? $"column_{c + 1}" : headers[c].Trim();
                    row[key] = c < values.Count ? values[c] : string.Empty;
                }
                records.Add(row);
            }
        }

        var json = JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true });
        return await WriteTextResultAsync(context, $"{safeBaseName}_converted.json", "json", "application/json", json, cancellationToken);
    }

    private static async Task<ProcessingResult> ConvertMarkdownToHtmlAsync(
        ProcessingContext context,
        string safeBaseName,
        CancellationToken cancellationToken)
    {
        var markdown = await File.ReadAllTextAsync(context.SourceFullPath, Encoding.UTF8, cancellationToken);
        var body = RenderSimpleMarkdown(markdown);

        var html = $$"""
            <!DOCTYPE html>
            <html lang="vi">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1.0" />
              <title>{{WebUtility.HtmlEncode(safeBaseName)}}</title>
              <style>
                body { font-family: system-ui, -apple-system, sans-serif; max-width: 820px; margin: 2rem auto; padding: 0 1.25rem; line-height: 1.6; color: #1e293b; }
                pre { background: #0f172a; color: #e2e8f0; padding: 1rem; border-radius: 8px; overflow-x: auto; }
                code { background: #f1f5f9; padding: 0.15rem 0.35rem; border-radius: 4px; font-family: monospace; }
                pre code { background: transparent; padding: 0; }
                h1, h2, h3 { color: #0f172a; }
              </style>
            </head>
            <body>
            {{body}}
            </body>
            </html>
            """;

        return await WriteTextResultAsync(context, $"{safeBaseName}_converted.html", "html", "text/html; charset=utf-8", html, cancellationToken);
    }

    private static async Task<ProcessingResult> ConvertTextToJsonAsync(
        ProcessingContext context,
        string safeBaseName,
        CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(context.SourceFullPath, Encoding.UTF8, cancellationToken);
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);
        var wordCount = text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Length;

        var payload = new
        {
            fileName = context.OriginalFileName,
            lineCount = lines.Length,
            wordCount,
            characterCount = text.Length,
            processedAt = DateTimeOffset.UtcNow,
            lines
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        return await WriteTextResultAsync(context, $"{safeBaseName}_converted.json", "json", "application/json", json, cancellationToken);
    }

    private static async Task<ProcessingResult> TransformTextAsync(
        ProcessingContext context,
        string safeBaseName,
        string mode,
        CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(context.SourceFullPath, Encoding.UTF8, cancellationToken);
        var transformed = mode switch
        {
            "lowercase" => text.ToLowerInvariant(),
            _ => text.ToUpperInvariant()
        };

        return await WriteTextResultAsync(context, $"{safeBaseName}_{mode}.txt", "txt", "text/plain; charset=utf-8", transformed, cancellationToken);
    }

    private static async Task<ProcessingResult> WriteTextResultAsync(
        ProcessingContext context,
        string resultFileName,
        string extension,
        string contentType,
        string content,
        CancellationToken cancellationToken)
    {
        var storedResultName = $"{context.JobId:N}_converted.{extension}";
        var fullResultPath = Path.Combine(context.ResultsRootPath, storedResultName);
        var relativePath = Path.Combine(context.ResultsFolder, storedResultName).Replace('\\', '/');

        await File.WriteAllTextAsync(fullResultPath, content, Encoding.UTF8, cancellationToken);
        return new ProcessingResult(relativePath, resultFileName, contentType, new FileInfo(fullResultPath).Length);
    }

    private static (string TargetFormat, string Mode) ParseOptions(string? optionsJson, string sourceExt)
    {
        string? targetFormat = null;
        var mode = "uppercase";

        if (!string.IsNullOrWhiteSpace(optionsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(optionsJson);
                var root = doc.RootElement;

                if (root.TryGetProperty("targetFormat", out var tf) && !string.IsNullOrWhiteSpace(tf.GetString()))
                    targetFormat = tf.GetString()!.Trim().TrimStart('.').ToLowerInvariant();
                else if (root.TryGetProperty("format", out var f) && !string.IsNullOrWhiteSpace(f.GetString()))
                    targetFormat = f.GetString()!.Trim().TrimStart('.').ToLowerInvariant();

                if (root.TryGetProperty("mode", out var m) && !string.IsNullOrWhiteSpace(m.GetString()))
                    mode = m.GetString()!.Trim().ToLowerInvariant();
            }
            catch (JsonException)
            {
                // Ignore invalid options JSON
            }
        }

        targetFormat ??= sourceExt switch
        {
            ".csv" => "json",
            ".md" or ".markdown" => "html",
            ".txt" or ".log" => "json",
            _ when ImageExtensions.Contains(sourceExt) => "webp",
            _ => "txt"
        };

        return (targetFormat, mode);
    }

    private static List<string> SplitCsvLine(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (ch == ',' && !inQuotes)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        result.Add(current.ToString());
        return result;
    }

    private static string RenderSimpleMarkdown(string markdown)
    {
        var lines = markdown.Split(["\r\n", "\n"], StringSplitOptions.None);
        var sb = new StringBuilder();
        var inList = false;
        var inCode = false;

        foreach (var rawLine in lines)
        {
            if (rawLine.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                if (!inCode) { sb.AppendLine("<pre><code>"); inCode = true; }
                else { sb.AppendLine("</code></pre>"); inCode = false; }
                continue;
            }

            if (inCode)
            {
                sb.AppendLine(WebUtility.HtmlEncode(rawLine));
                continue;
            }

            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                continue;
            }

            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                sb.AppendLine($"<h3>{FormatInline(line[4..])}</h3>");
            }
            else if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                sb.AppendLine($"<h2>{FormatInline(line[3..])}</h2>");
            }
            else if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                sb.AppendLine($"<h1>{FormatInline(line[2..])}</h1>");
            }
            else if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
            {
                if (!inList) { sb.AppendLine("<ul>"); inList = true; }
                sb.AppendLine($"  <li>{FormatInline(line[2..])}</li>");
            }
            else
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                sb.AppendLine($"<p>{FormatInline(line)}</p>");
            }
        }

        if (inList) sb.AppendLine("</ul>");
        if (inCode) sb.AppendLine("</code></pre>");
        return sb.ToString();
    }

    private static string FormatInline(string text)
    {
        var encoded = WebUtility.HtmlEncode(text);
        encoded = Regex.Replace(encoded, @"`([^`]+)`", "<code>$1</code>");
        encoded = Regex.Replace(encoded, @"\*\*([^*]+)\*\*", "<strong>$1</strong>");
        encoded = Regex.Replace(encoded, @"\*([^*]+)\*", "<em>$1</em>");
        return encoded;
    }
}
