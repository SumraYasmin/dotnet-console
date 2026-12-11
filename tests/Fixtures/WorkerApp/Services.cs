using Microsoft.Extensions.Hosting;

namespace WorkerApp;

public interface IClock
{
    DateOnly Today { get; }
}

public class FixedClock : IClock
{
    public DateOnly Today => new(2026, 12, 11);
}

/// <summary>Fails loudly if dotnet console ever starts hosted services.</summary>
public class Ticker : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        throw new InvalidOperationException("Hosted services must not start inside dotnet console.");
}
