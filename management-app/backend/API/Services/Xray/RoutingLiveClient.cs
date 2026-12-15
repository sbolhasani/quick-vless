using System.Diagnostics;
using System.Text.Json.Nodes;

namespace API.Services.Xray;

// Use the pinned Core's own JSON -> typed protobuf compiler rather than maintaining
// a second copy of its changing router protobuf schema in C#.
public sealed class RoutingLiveClient(XrayOptions options, IConfiguration configuration)
{
    private string Server => configuration["Xray:StatsServer"] ?? "127.0.0.1:10085";

    public async Task ReplaceAsync(string candidatePath, JsonArray expectedRules, CancellationToken ct)
    {
        await RunAsync(["api", "adrules", "-s", Server, "-t", "30", candidatePath], ct);
        await VerifyAsync(expectedRules, ct);
    }

    public async Task VerifyAsync(JsonArray expectedRules, CancellationToken ct)
    {
        var response = JsonNode.Parse(await RunAsync(["api", "lsrules", "-s", Server, "-t", "10"], ct)) as JsonObject
            ?? throw new InvalidOperationException("Invalid routing API response.");
        var actual = ((response["rules"] ?? response["Rules"]) as JsonArray ?? throw new InvalidOperationException("Missing rule list."))
            .Select(r => ((string?)(r?["ruleTag"] ?? r?["RuleTag"]), (string?)(r?["tag"] ?? r?["Tag"]))).ToArray();
        var expected = expectedRules.Select(r => ((string?)r?["ruleTag"], (string?)r?["outboundTag"])).ToArray();
        if (!actual.SequenceEqual(expected)) throw new InvalidOperationException("Routing API did not confirm the candidate rule table.");
    }

    public async Task<string> VersionAsync(CancellationToken ct) => (await RunAsync(["version"], ct)).Split('\n')[0].Trim();

    private async Task<string> RunAsync(string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(options.BinaryPath) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Xray CLI.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var result = await stdout;
            await stderr;
            if (process.ExitCode != 0) throw new InvalidOperationException("Xray routing CLI rejected the operation.");
            return result;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }
}
