using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AsyncFileProcessing.Shared.Persistence;

public static class DbInitializer
{
    public static async Task EnsureDatabaseReadyAsync(
        IServiceProvider serviceProvider,
        ILogger logger,
        int maxAttempts = 12,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = serviceProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.EnsureCreatedAsync(cancellationToken);
                logger.LogInformation("Database schema verified successfully on attempt {Attempt}", attempt);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && !cancellationToken.IsCancellationRequested)
            {
                var delaySeconds = Math.Min(2 * attempt, 10);
                logger.LogWarning(
                    ex,
                    "Database not ready (attempt {Attempt}/{MaxAttempts}). Retrying in {Delay}s...",
                    attempt, maxAttempts, delaySeconds);
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
            }
        }

        // Last attempt throws loudly only after retries are exhausted if called without fallback
        using var finalScope = serviceProvider.CreateScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await finalDb.Database.EnsureCreatedAsync(cancellationToken);
    }
}
