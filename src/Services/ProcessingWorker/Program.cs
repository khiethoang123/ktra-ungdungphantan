using AsyncFileProcessing.Shared.Messaging;
using AsyncFileProcessing.Shared.Persistence;
using AsyncFileProcessing.Shared.Storage;
using Microsoft.EntityFrameworkCore;
using ProcessingWorker;
using ProcessingWorker.Processors;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required.");

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString, npgsql =>
        npgsql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null)));

builder.Services.AddSingleton<IFileProcessor, CompressProcessor>();
builder.Services.AddSingleton<IFileProcessor, ThumbnailProcessor>();
builder.Services.AddSingleton<IFileProcessor, ConvertProcessor>();

builder.Services.AddSingleton<Worker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Worker>());

var app = builder.Build();

await DbInitializer.EnsureDatabaseReadyAsync(app.Services, app.Logger);

app.MapGet("/", () => Results.Ok(new
{
    service = "processing-worker",
    status = "Running",
    processors = new[] { "compress", "thumbnail", "convert" }
}));

app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy", service = "processing-worker" }));

app.MapGet("/health/ready", async (AppDbContext db, Worker worker, CancellationToken ct) =>
{
    bool dbOk;
    try { dbOk = await db.Database.CanConnectAsync(ct); }
    catch { dbOk = false; }

    var rabbitOk = worker.IsConnected;
    var payload = new
    {
        status = dbOk && rabbitOk ? "Healthy" : (dbOk ? "Degraded" : "Unhealthy"),
        service = "processing-worker",
        dependencies = new
        {
            database = dbOk ? "Healthy" : "Unhealthy",
            rabbitmq = rabbitOk ? "Healthy" : "Unhealthy"
        },
        timestamp = DateTimeOffset.UtcNow
    };

    return dbOk
        ? Results.Ok(payload)
        : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapGet("/health", async (AppDbContext db, Worker worker, CancellationToken ct) =>
{
    bool dbOk;
    try { dbOk = await db.Database.CanConnectAsync(ct); }
    catch { dbOk = false; }

    return Results.Ok(new
    {
        status = dbOk && worker.IsConnected ? "Healthy" : "Degraded",
        service = "processing-worker",
        dependencies = new
        {
            database = dbOk ? "Healthy" : "Unhealthy",
            rabbitmq = worker.IsConnected ? "Healthy" : "Unhealthy"
        },
        timestamp = DateTimeOffset.UtcNow
    });
});

app.Run();
