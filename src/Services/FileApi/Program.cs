using System.Text.Json.Serialization;
using AsyncFileProcessing.Shared.Messaging;
using AsyncFileProcessing.Shared.Persistence;
using AsyncFileProcessing.Shared.Storage;
using FileApi.Endpoints;
using FileApi.Messaging;
using FileApi.Middleware;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));

var storageOptions = builder.Configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions();
storageOptions.EnsureDirectories();

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = storageOptions.MaxUploadSizeBytes;
});

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = storageOptions.MaxUploadSizeBytes + (1024 * 1024);
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required.");

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString, npgsql =>
        npgsql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null)));

builder.Services.AddSingleton<IJobPublisher, JobPublisher>();
builder.Services.AddHostedService<OutboxDispatcherService>();

builder.Services.AddOpenApi();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
});

var app = builder.Build();

// Wait for PostgreSQL and ensure schema exists (with retry for startup resilience)
await DbInitializer.EnsureDatabaseReadyAsync(app.Services, app.Logger);

app.UseCors();
app.UseMiddleware<CorrelationIdMiddleware>();

app.MapOpenApi();

app.MapGet("/", () => Results.Ok(new
{
    service = "File API",
    topic = "Đề tài 05 - Hệ thống xử lý tệp bất đồng bộ",
    endpoints = new[]
    {
        "POST /files",
        "GET /files",
        "GET /files/{id}",
        "GET /files/{id}/result",
        "POST /jobs",
        "GET /jobs",
        "GET /jobs/{id}",
        "GET /jobs/{id}/result",
        "GET /health",
        "GET /openapi/v1.json"
    }
})).WithTags("Meta");

// Health checks (live & ready)
app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy", service = "file-api" }))
    .WithTags("Health");

app.MapGet("/health/ready", async (AppDbContext db, IJobPublisher publisher, CancellationToken ct) =>
{
    bool dbOk;
    try { dbOk = await db.Database.CanConnectAsync(ct); }
    catch { dbOk = false; }

    var rabbitOk = await publisher.CheckConnectivityAsync(ct);

    var payload = new
    {
        status = dbOk && rabbitOk ? "Healthy" : (dbOk ? "Degraded" : "Unhealthy"),
        service = "file-api",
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
}).WithTags("Health");

app.MapGet("/health", async (AppDbContext db, IJobPublisher publisher, CancellationToken ct) =>
{
    bool dbOk;
    try { dbOk = await db.Database.CanConnectAsync(ct); }
    catch { dbOk = false; }

    var rabbitOk = await publisher.CheckConnectivityAsync(ct);

    return Results.Ok(new
    {
        status = dbOk && rabbitOk ? "Healthy" : (dbOk ? "Degraded" : "Unhealthy"),
        service = "file-api",
        dependencies = new
        {
            database = dbOk ? "Healthy" : "Unhealthy",
            rabbitmq = rabbitOk ? "Healthy" : "Unhealthy"
        },
        timestamp = DateTimeOffset.UtcNow
    });
}).WithTags("Health");

app.MapFileEndpoints();
app.MapJobEndpoints();

app.Run();
