namespace API.Services.Xray;

public sealed class GeoDataUpdateService(
    XrayRuntime runtime, XrayOptions options, IConfiguration configuration,
    GeoDataStager stager, ILogger<GeoDataUpdateService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Only deployed profile-mode instances stage data; local tests and legacy
        // instances without a shared GeoData directory do not access the network.
        var stage = options.IsProfileMode && options.RequireBinary &&
            !string.IsNullOrWhiteSpace(configuration["Xray:GeoDataDir"]);
        var nextDownload = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            if (stage && DateTimeOffset.UtcNow >= nextDownload)
            {
                try
                {
                    await stager.StageAsync(stoppingToken);
                    nextDownload = DateTimeOffset.UtcNow.AddDays(1);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "GeoData staging failed; existing data retained.");
                    nextDownload = DateTimeOffset.UtcNow.AddHours(1);
                }
            }
            if (runtime.RoutingRequested && !runtime.RoutingReady)
                await runtime.InitializeAsync(stoppingToken);
            await runtime.UpdateGeoDataAsync(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
