using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);

var fileApiBaseUrl = builder.Configuration["FileApi:BaseUrl"]?.TrimEnd('/')
    ?? "http://localhost:5001";

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 52_428_800; // 50 MB
});

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 53_477_376; // 51 MB
});

builder.Services.AddHttpClient("FileApi", client =>
{
    client.BaseAddress = new Uri(fileApiBaseUrl + "/");
    client.Timeout = TimeSpan.FromMinutes(2);
});

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy", service = "web-client" }));

app.MapGet("/health", () => Results.Ok(new
{
    status = "Healthy",
    service = "web-client",
    fileApiBaseUrl
}));

// Lightweight reverse proxy from /api/* -> FileApi (using Docker service name inside Compose)
app.Map("/api/{**path}", async (string? path, HttpContext context, IHttpClientFactory httpClientFactory) =>
{
    var client = httpClientFactory.CreateClient("FileApi");
    var targetPath = $"{path ?? string.Empty}{context.Request.QueryString}";

    using var upstreamRequest = new HttpRequestMessage(new HttpMethod(context.Request.Method), targetPath);

    if (context.Request.Headers.TryGetValue("X-Correlation-ID", out var correlationId))
        upstreamRequest.Headers.TryAddWithoutValidation("X-Correlation-ID", correlationId.ToArray());

    if (HttpMethods.IsPost(context.Request.Method) ||
        HttpMethods.IsPut(context.Request.Method) ||
        HttpMethods.IsPatch(context.Request.Method))
    {
        var content = new StreamContent(context.Request.Body);
        if (!string.IsNullOrWhiteSpace(context.Request.ContentType))
            content.Headers.TryAddWithoutValidation("Content-Type", context.Request.ContentType);
        upstreamRequest.Content = content;
    }

    try
    {
        using var upstreamResponse = await client.SendAsync(
            upstreamRequest,
            HttpCompletionOption.ResponseHeadersRead,
            context.RequestAborted);

        context.Response.StatusCode = (int)upstreamResponse.StatusCode;

        foreach (var header in upstreamResponse.Headers)
        {
            if (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;
            context.Response.Headers[header.Key] = header.Value.ToArray();
        }

        foreach (var header in upstreamResponse.Content.Headers)
        {
            if (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                upstreamResponse.StatusCode == System.Net.HttpStatusCode.NoContent)
                continue;
            context.Response.Headers[header.Key] = header.Value.ToArray();
        }

        context.Response.Headers.Remove("transfer-encoding");
        await upstreamResponse.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
    }
    catch (HttpRequestException ex)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new
        {
            error = "File API unavailable",
            detail = ex.Message,
            target = fileApiBaseUrl
        });
    }
});

app.MapFallbackToFile("index.html");

app.Run();
