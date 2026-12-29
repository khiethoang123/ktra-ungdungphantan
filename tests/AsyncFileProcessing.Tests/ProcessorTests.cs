using System.IO.Compression;
using System.Text.Json;
using AsyncFileProcessing.Shared.Entities;
using AsyncFileProcessing.Shared.Enums;
using AsyncFileProcessing.Shared.Persistence;
using Microsoft.EntityFrameworkCore;
using ProcessingWorker.Processors;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace AsyncFileProcessing.Tests;

public class ProcessorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _uploadsDir;
    private readonly string _resultsDir;

    public ProcessorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"afp_tests_{Guid.NewGuid():N}");
        _uploadsDir = Path.Combine(_tempDir, "uploads");
        _resultsDir = Path.Combine(_tempDir, "results");
        Directory.CreateDirectory(_uploadsDir);
        Directory.CreateDirectory(_resultsDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task CompressProcessor_CreatesValidZipContainingOriginalFile()
    {
        var sourcePath = Path.Combine(_uploadsDir, "hello.txt");
        await File.WriteAllTextAsync(sourcePath, "Hello Distributed Systems - Topic 05!");

        var processor = new CompressProcessor();
        var ctx = new ProcessingContext(Guid.NewGuid(), sourcePath, "hello.txt", "text/plain", """{"level":"smallest"}""", _resultsDir, "results");

        var result = await processor.ProcessAsync(ctx, CancellationToken.None);

        Assert.Equal("application/zip", result.ContentType);
        Assert.EndsWith("_compressed.zip", result.ResultFileName);

        var zipFullPath = Path.Combine(_tempDir, result.RelativeResultPath);
        Assert.True(File.Exists(zipFullPath));

        using var archive = ZipFile.OpenRead(zipFullPath);
        var entry = Assert.Single(archive.Entries);
        Assert.Equal("hello.txt", entry.Name);
        using var reader = new StreamReader(entry.Open());
        Assert.Equal("Hello Distributed Systems - Topic 05!", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task CompressProcessor_MissingSource_ThrowsPermanentException()
    {
        var processor = new CompressProcessor();
        var ctx = new ProcessingContext(Guid.NewGuid(), Path.Combine(_uploadsDir, "missing.txt"), "missing.txt", "text/plain", null, _resultsDir, "results");

        await Assert.ThrowsAsync<PermanentProcessingException>(() => processor.ProcessAsync(ctx, CancellationToken.None));
    }

    [Fact]
    public async Task ThumbnailProcessor_ResizesImagePreservingAspectRatio()
    {
        var sourcePath = Path.Combine(_uploadsDir, "sample.png");
        using (var img = new Image<Rgba32>(800, 400, new Rgba32(100, 149, 237)))
        {
            await img.SaveAsPngAsync(sourcePath);
        }

        var processor = new ThumbnailProcessor();
        var ctx = new ProcessingContext(
            Guid.NewGuid(),
            sourcePath,
            "sample.png",
            "image/png",
            """{"width":200,"height":200,"format":"webp"}""",
            _resultsDir,
            "results");

        var result = await processor.ProcessAsync(ctx, CancellationToken.None);

        Assert.Equal("image/webp", result.ContentType);
        var thumbFullPath = Path.Combine(_tempDir, result.RelativeResultPath);
        Assert.True(File.Exists(thumbFullPath));

        using var resized = await Image.LoadAsync(thumbFullPath);
        Assert.Equal(200, resized.Width);
        Assert.Equal(100, resized.Height);
    }

    [Fact]
    public async Task ThumbnailProcessor_NonImageFile_ThrowsPermanentException()
    {
        var sourcePath = Path.Combine(_uploadsDir, "notes.txt");
        await File.WriteAllTextAsync(sourcePath, "not an image");

        var processor = new ThumbnailProcessor();
        var ctx = new ProcessingContext(Guid.NewGuid(), sourcePath, "notes.txt", "text/plain", null, _resultsDir, "results");

        await Assert.ThrowsAsync<PermanentProcessingException>(() => processor.ProcessAsync(ctx, CancellationToken.None));
    }

    [Fact]
    public async Task ConvertProcessor_ImagePngToJpg_Succeeds()
    {
        var sourcePath = Path.Combine(_uploadsDir, "photo.png");
        using (var img = new Image<Rgba32>(120, 90, new Rgba32(34, 139, 34)))
        {
            await img.SaveAsPngAsync(sourcePath);
        }

        var processor = new ConvertProcessor();
        var ctx = new ProcessingContext(
            Guid.NewGuid(),
            sourcePath,
            "photo.png",
            "image/png",
            """{"targetFormat":"jpg"}""",
            _resultsDir,
            "results");

        var result = await processor.ProcessAsync(ctx, CancellationToken.None);

        Assert.Equal("image/jpeg", result.ContentType);
        Assert.EndsWith(".jpg", result.ResultFileName);
        Assert.True(result.SizeBytes > 0);
    }

    [Fact]
    public async Task ConvertProcessor_CsvToJson_HandlesQuotedFields()
    {
        var sourcePath = Path.Combine(_uploadsDir, "students.csv");
        await File.WriteAllTextAsync(sourcePath, "name,city,score\n\"Nguyen, An\",Hanoi,9.5\nTran Binh,HCMC,8.8");

        var processor = new ConvertProcessor();
        var ctx = new ProcessingContext(
            Guid.NewGuid(),
            sourcePath,
            "students.csv",
            "text/csv",
            """{"targetFormat":"json"}""",
            _resultsDir,
            "results");

        var result = await processor.ProcessAsync(ctx, CancellationToken.None);
        var json = await File.ReadAllTextAsync(Path.Combine(_tempDir, result.RelativeResultPath));

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
        Assert.Equal("Nguyen, An", doc.RootElement[0].GetProperty("name").GetString());
        Assert.Equal("Hanoi", doc.RootElement[0].GetProperty("city").GetString());
    }

    [Fact]
    public async Task ConvertProcessor_MarkdownToHtml_RendersExpectedTags()
    {
        var sourcePath = Path.Combine(_uploadsDir, "readme.md");
        await File.WriteAllTextAsync(sourcePath, "# Title\n\n- **Bold** item\n- `code`");

        var processor = new ConvertProcessor();
        var ctx = new ProcessingContext(
            Guid.NewGuid(),
            sourcePath,
            "readme.md",
            "text/markdown",
            """{"targetFormat":"html"}""",
            _resultsDir,
            "results");

        var result = await processor.ProcessAsync(ctx, CancellationToken.None);
        var html = await File.ReadAllTextAsync(Path.Combine(_tempDir, result.RelativeResultPath));

        Assert.Contains("<h1>Title</h1>", html);
        Assert.Contains("<strong>Bold</strong>", html);
        Assert.Contains("<code>code</code>", html);
    }

    [Fact]
    public async Task ConvertProcessor_TextUppercase_Succeeds()
    {
        var sourcePath = Path.Combine(_uploadsDir, "msg.txt");
        await File.WriteAllTextAsync(sourcePath, "hello world");

        var processor = new ConvertProcessor();
        var ctx = new ProcessingContext(
            Guid.NewGuid(),
            sourcePath,
            "msg.txt",
            "text/plain",
            """{"targetFormat":"txt","mode":"uppercase"}""",
            _resultsDir,
            "results");

        var result = await processor.ProcessAsync(ctx, CancellationToken.None);
        var content = await File.ReadAllTextAsync(Path.Combine(_tempDir, result.RelativeResultPath));

        Assert.Equal("HELLO WORLD", content);
    }

    [Fact]
    public async Task ConvertProcessor_UnsupportedConversion_ThrowsPermanentException()
    {
        var sourcePath = Path.Combine(_uploadsDir, "data.bin");
        await File.WriteAllBytesAsync(sourcePath, [1, 2, 3, 4]);

        var processor = new ConvertProcessor();
        var ctx = new ProcessingContext(
            Guid.NewGuid(),
            sourcePath,
            "data.bin",
            "application/octet-stream",
            """{"targetFormat":"pdf"}""",
            _resultsDir,
            "results");

        await Assert.ThrowsAsync<PermanentProcessingException>(() => processor.ProcessAsync(ctx, CancellationToken.None));
    }

    [Fact]
    public async Task AppDbContext_PersistsFileAndJobWithOutboxFlags()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"afp_db_{Guid.NewGuid():N}")
            .Options;

        await using var db = new AppDbContext(options);

        var file = new FileRecord
        {
            OriginalFileName = "report.csv",
            StoredFileName = "abc_report.csv",
            ContentType = "text/csv",
            SizeBytes = 123,
            StoragePath = "uploads/abc_report.csv"
        };

        var job = new ProcessingJob
        {
            File = file,
            ProcessingType = ProcessingType.Convert,
            Status = JobStatus.Pending,
            IsPublished = false,
            CorrelationId = "corr-123"
        };

        db.Jobs.Add(job);
        await db.SaveChangesAsync();

        var loaded = await db.Jobs.Include(j => j.File).SingleAsync(j => j.Id == job.Id);
        Assert.Equal(JobStatus.Pending, loaded.Status);
        Assert.False(loaded.IsPublished);
        Assert.Equal("report.csv", loaded.File.OriginalFileName);
    }
}
