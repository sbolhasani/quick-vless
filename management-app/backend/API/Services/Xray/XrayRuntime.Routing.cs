using System.Text.Json;
using System.Text.Json.Nodes;
using API.Models;

namespace API.Services.Xray;

public sealed partial class XrayRuntime
{
    private string RoutingJournalPath => Path.Combine(options.RuntimeDir, "routing.pending.json");
    private string RoutingActivePath => Path.Combine(options.RuntimeDir, "routing.active");
    private string RoutingHashPath => Path.Combine(options.RuntimeDir, "routing.applied.sha256");
    private bool _routingReady;
    public bool RoutingReady => _routingReady && !File.Exists(RoutingJournalPath);
    private IReadOnlyDictionary<string, RoutingCategory> _routingCatalog = new Dictionary<string, RoutingCategory>();

    public IReadOnlyDictionary<string, RoutingCategory> RoutingCategories => _routingCatalog;

    // This path is deliberately unavailable until startup/deployment reconciliation is implemented.
    public async Task ReplaceRoutingProfilesAsync(Func<RoutingProfile[], RoutingProfile[]> change, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!RoutingReady || routingProfiles is null || routingLive is null)
                throw new InvalidOperationException("Routing is unavailable.");
            var previous = await routingProfiles.ReadAsync();
            var next = change(previous).Select(p => RoutingValidation.Normalize(p, _routingCatalog)).ToArray();
            var allUsers = await users.GetAllAsync();
            var ids = next.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            if (allUsers.Any(u => !ids.Contains(u.RoutingProfileId ?? "default")))
                throw new InvalidOperationException("Routing profile is still assigned to a user.");
            var profile = catalog.Find(_selectedProfile ?? options.DefaultProfile) ??
                throw new InvalidOperationException("Connection profile unavailable.");
            var candidate = RoutingCompiler.Apply(XrayRuntimeConfigBuilder.Build(profile.Config!,
                allUsers.Where(u => u.Enabled), options.ApiPort, true), next, _routingCatalog);
            var structure = XrayRuntimeConfigBuilder.StructureHash(candidate, profile.Name, true);
            if (ReadTrimmed(options.StructureHashPath) != structure)
                throw new InvalidOperationException("Routing operation requires structural reconciliation.");
            var oldConfig = TryReadConfig(options.RuntimeConfigPath) ?? throw new InvalidOperationException("No applied config.");
            var oldRules = oldConfig["routing"]!["rules"]!.AsArray();
            var newRules = candidate["routing"]!["rules"]!.AsArray();
            await WriteAtomicAsync(options.CandidateConfigPath, XrayRuntimeConfigBuilder.Serialize(candidate));
            var result = await tester.TestAsync(options.CandidateConfigPath, ct);
            if (!result.Passed) throw new InvalidOperationException("Candidate config failed validation.");
            await WriteAtomicAsync(RoutingJournalPath, JsonSerializer.Serialize(new { Previous = previous, Config = oldConfig.ToJsonString() }));
            try
            {
                await routingLive.ReplaceAsync(options.CandidateConfigPath, newRules, ct);
                await WriteAtomicAsync(options.RuntimeConfigPath, XrayRuntimeConfigBuilder.Serialize(candidate));
                await routingProfiles.SaveAsync(next);
                await WriteAtomicAsync(RoutingHashPath, RuleHash(newRules));
                File.Delete(RoutingJournalPath);
            }
            catch
            {
                try
                {
                    await WriteAtomicAsync(options.CandidateConfigPath, XrayRuntimeConfigBuilder.Serialize(oldConfig));
                    await routingLive.ReplaceAsync(options.CandidateConfigPath, oldRules, CancellationToken.None);
                    await WriteAtomicAsync(options.RuntimeConfigPath, XrayRuntimeConfigBuilder.Serialize(oldConfig));
                    await routingProfiles.SaveAsync(previous);
                    await WriteAtomicAsync(RoutingHashPath, RuleHash(oldRules));
                    File.Delete(RoutingJournalPath);
                }
                catch
                {
                    _routingReady = false;
                    SetError("Routing rollback failed; recovery required.");
                }
                throw;
            }
        }
        finally { _lock.Release(); }
    }

    private static string RuleHash(JsonArray rules) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rules.ToJsonString())));
}
