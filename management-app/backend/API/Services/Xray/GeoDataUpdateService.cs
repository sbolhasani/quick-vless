namespace API.Services.Xray;

public sealed class GeoDataUpdateService(XrayRuntime runtime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (runtime.RoutingRequested && !runtime.RoutingReady)
                await runtime.InitializeAsync(stoppingToken);
            await runtime.UpdateGeoDataAsync(stoppingToken);
        }
    }
}
