using System.Text.RegularExpressions;

namespace AsyncFileProcessing.Shared.Storage;

public class StorageOptions
{
    public const string SectionName = "Storage";

    public string RootPath { get; set; } = "/data/storage";
    public string UploadsFolder { get; set; } = "uploads";
    public string ResultsFolder { get; set; } = "results";
    public long MaxUploadSizeBytes { get; set; } = 52_428_800; // 50 MB

    public string UploadsPath => Path.Combine(RootPath, UploadsFolder);
    public string ResultsPath => Path.Combine(RootPath, ResultsFolder);

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(UploadsPath);
        Directory.CreateDirectory(ResultsPath);
    }

    public string ResolveFullPath(string relativeOrAbsolutePath)
    {
        if (Path.IsPathRooted(relativeOrAbsolutePath))
            return relativeOrAbsolutePath;

        return Path.GetFullPath(Path.Combine(RootPath, relativeOrAbsolutePath));
    }

    public static string SanitizeFileName(string fileName)
    {
        var baseName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(baseName))
            return "file.bin";

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(baseName.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        cleaned = Regex.Replace(cleaned, @"\s+", "_");
        return cleaned.Length > 150 ? cleaned[^150..] : cleaned;
    }
}
