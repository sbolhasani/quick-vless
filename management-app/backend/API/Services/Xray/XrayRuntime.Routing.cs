using System.Text.Json;
using System.Text.Json.Nodes;
using API.Models;

namespace API.Services.Xray;

public sealed partial class XrayRuntime
{
    private string RoutingJournalPath => Path.Combine(options.RuntimeDir, "routing.pending.json");
    private string RoutingActivePath => Path.Combine(options.RuntimeDir, "routing.active");
    private string RoutingHashPath => Path.Combine(options.RuntimeDir, "routing.applied.sha256");
    private string HoldPath => Path.Combine(options.RuntimeDir, "routing.hold");
    private string HoldAckPath => Path.Combine(options.RuntimeDir, "routing.hold.applied");
    private string RestartPath => Path.Combine(options.RuntimeDir, "restart.request");
    private string InstancePath => Path.Combine(options.RuntimeDir, "running.instance");
    private bool _routingReady;
    public bool RoutingRequested => options.RoutingEnabled || File.Exists(RoutingActivePath) || File.Exists(RoutingJournalPath);
    public bool RoutingReady => _routingReady && !File.Exists(RoutingJournalPath) &&
        File.Exists(InstancePath) && ReadTrimmed(options.StructureHashPath) is { } wanted &&
        wanted == ReadTrimmed(options.RunningHashPath);
    private IReadOnlyDictionary<string, RoutingCategory> _routingCatalog = new Dictionary<string, RoutingCategory>();
    public IReadOnlyDictionary<string, RoutingCategory> RoutingCategories => _routingCatalog;
    private string ActiveGeo => Path.Combine(geoData!.DirectoryPath, "active.json");
    private string ReadyGeo => Path.Combine(geoData!.DirectoryPath, "ready.json");
    private static readonly JsonSerializerOptions GeoJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };

    private sealed record Journal(RuntimeSnapshot Runtime, List<User> Users, RoutingProfile[] Profiles,
        string? ActiveGeo, string? ActiveMarker, string? Selected, string? RuleHash);

    private static string? ReadFile(string path) => File.Exists(path) ? File.ReadAllText(path) : null;
    private static async Task RestoreFile(string path, string? value)
    {
        if (value is null) File.Delete(path);
        else await WriteAtomicAsync(path, value);
    }

    private async Task InitializeRoutingLocked(CancellationToken ct)
    {
        _routingReady = false;
        try
        {
            if (!options.IsProfileMode || !restartMonitor.IsEnabled || !options.RequireBinary ||
                routingProfiles is null || routingLive is null || geoData is null ||
                ReadTrimmed(Path.Combine(options.RuntimeDir, "routing.launcher")) != "2" ||
                string.IsNullOrWhiteSpace(options.ExpectedCoreVersion))
                throw new InvalidOperationException("Routing infrastructure is not ready.");
            var local = await routingLive.VersionAsync(ct);
            var remote = ReadTrimmed(Path.Combine(options.RuntimeDir, "core.version"));
            var expected = "Xray " + options.ExpectedCoreVersion + " ";
            if (!local.StartsWith(expected, StringComparison.Ordinal) || remote is null || !remote.StartsWith(expected, StringComparison.Ordinal))
                throw new InvalidOperationException("Xray binary version mismatch.");
            if (File.Exists(RoutingJournalPath))
            {
                var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(RoutingJournalPath))
                    ?? throw new InvalidDataException("Invalid routing journal.");
                await RecoverLocked(journal);
            }
            else File.Delete(HoldPath); // A completed transaction may have left its hold behind.
            var marker = File.Exists(ActiveGeo) ? "active.json" : "ready.json";
            if (File.Exists(RoutingActivePath) && marker != "active.json")
                throw new InvalidOperationException("Active GeoData is missing.");
            var (manifest, categories) = await geoData.ReadAsync(marker, ct);
            var profile = ConnectionProfile((await settings.GetAsync()).XrayActiveProfile ?? options.DefaultProfile);
            var all = await users.GetAllAsync();
            var profiles = await routingProfiles.ReadAsync();
            await CommitLocked(profile, all, profiles, categories, manifest, forceRestart: !File.Exists(RoutingActivePath), ct);
            if (marker == "ready.json") File.Delete(ReadyGeo);
        }
        catch (Exception)
        {
            _routingReady = false;
            SetError("Routing initialization failed. Previous deployment retained where recovery succeeded.");
        }
    }

    private XrayProfile ConnectionProfile(string name)
    {
        var p = catalog.Find(name);
        if (p is null || !p.IsValid) throw new InvalidOperationException("Connection profile unavailable.");
        return p;
    }

    private async Task<ActivationResult> ActivateRoutingLocked(string name, CancellationToken ct)
    {
        if (!RoutingReady) return new(ActivationStatus.Busy, Message: "Routing is not ready.");
        try
        {
            var profile = ConnectionProfile(name);
            await CommitLocked(profile, await users.GetAllAsync(), await routingProfiles!.ReadAsync(),
                _routingCatalog, null, forceRestart: false, ct);
            return new(ActivationStatus.Activated, Active: name);
        }
        catch (Exception) { return new(ActivationStatus.RolledBack, Message: "Connection profile could not be applied."); }
    }

    public async Task ReplaceRoutingProfilesAsync(Func<RoutingProfile[], RoutingProfile[]> change, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            EnsureRoutingReady();
            var next = change(await routingProfiles!.ReadAsync()).Select(p => RoutingValidation.Normalize(p, _routingCatalog)).ToArray();
            await CommitLocked(ConnectionProfile(_selectedProfile!), await users.GetAllAsync(), next, _routingCatalog, null, false, ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<T> MutateRoutingUsersAsync<T>(Func<List<User>, T> change, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            EnsureRoutingReady();
            var previous = await users.GetAllAsync();
            var next = await users.GetAllAsync();
            var result = change(next);
            var profiles = await routingProfiles!.ReadAsync();
            ValidateAssignments(next, profiles);
            // Quota, expiry, ownership, and display metadata are application-only.
            // The generated Xray client list is unchanged for these operations.
            if (EnabledEmails(previous).SetEquals(EnabledEmails(next)))
                await users.SaveAllAsync(next);
            else
                await CommitLocked(ConnectionProfile(_selectedProfile!), next, profiles,
                    _routingCatalog, null, false, ct, clientsOnly: true);
            return result;
        }
        finally { _lock.Release(); }
    }

    public async Task UpdateGeoDataAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!RoutingReady || !File.Exists(ReadyGeo)) return;
            var (manifest, categories) = await geoData!.ReadAsync("ready.json", ct);
            await CommitLocked(ConnectionProfile(_selectedProfile!), await users.GetAllAsync(), await routingProfiles!.ReadAsync(),
                categories, manifest, false, ct);
            File.Delete(ReadyGeo);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Do not discard a candidate if recovery failed; retain evidence for startup recovery.
            if (RoutingReady && File.Exists(ReadyGeo))
                File.Move(ReadyGeo, Path.Combine(geoData!.DirectoryPath, "rejected.json"), overwrite: true);
            logger.LogWarning("GeoData candidate was not activated.");
        }
        finally { _lock.Release(); }
    }

    private void EnsureRoutingReady()
    {
        if (!RoutingReady || routingProfiles is null || routingLive is null)
            throw new InvalidOperationException("Routing is unavailable.");
    }

    private static HashSet<string> EnabledEmails(IEnumerable<User> all) =>
        all.Where(u => u.Enabled).Select(u => XrayUserIdentity.Encode(u, true)).ToHashSet(StringComparer.Ordinal);

    private static void ValidateAssignments(IEnumerable<User> all, IEnumerable<RoutingProfile> profiles)
    {
        var ids = profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        if (all.Any(u => !ids.Contains(u.RoutingProfileId ?? "default")))
            throw new ArgumentException("Routing profile is still assigned to a user or unknown.");
    }

    private async Task CommitLocked(XrayProfile profile, List<User> nextUsers, RoutingProfile[] nextProfiles,
        IReadOnlyDictionary<string, RoutingCategory> categories, GeoDataCatalog.Manifest? manifest, bool forceRestart, CancellationToken ct,
        bool clientsOnly = false)
    {
        ValidateAssignments(nextUsers, nextProfiles);
        JsonObject candidate;
        if (clientsOnly)
        {
            candidate = TryReadConfig(options.RuntimeConfigPath) ?? throw new InvalidOperationException("Missing applied config.");
            XrayRuntimeConfigBuilder.InjectClients(candidate, nextUsers.Where(u => u.Enabled), routingIdentity: true);
        }
        else
            candidate = RoutingCompiler.Apply(XrayRuntimeConfigBuilder.Build(profile.Config!,
                nextUsers.Where(u => u.Enabled), options.ApiPort, true), nextProfiles, categories);
        var hash = XrayRuntimeConfigBuilder.StructureHash(candidate, profile.Name, true);
        var rules = candidate["routing"]!["rules"]!.AsArray();
        var old = new Journal(RuntimeSnapshot.Capture(options), await users.GetAllAsync(), await routingProfiles!.ReadAsync(),
            ReadFile(ActiveGeo), ReadFile(RoutingActivePath), (await settings.GetAsync()).XrayActiveProfile, ReadFile(RoutingHashPath));
        var coreAnswers = await xray.ProbeAsync();
        var structural = forceRestart || old.Runtime.StructureHash != hash || ReadTrimmed(options.RunningHashPath) != hash || !coreAnswers;
        if (clientsOnly && structural)
            throw new InvalidOperationException("Routing runtime requires reconciliation before changing users.");
        var previousRules = old.Runtime.Config is null ? null : JsonNode.Parse(old.Runtime.Config)?["routing"]?["rules"];
        var rulesChanged = !JsonNode.DeepEquals(previousRules, rules);
        Directory.CreateDirectory(options.RuntimeDir);
        if (!clientsOnly)
        {
            await WriteAtomicAsync(options.CandidateConfigPath, XrayRuntimeConfigBuilder.Serialize(candidate));
            if ((structural || rulesChanged || manifest is not null || !_routingReady) &&
                !(await tester.TestAsync(options.CandidateConfigPath, ct)).Passed)
                throw new InvalidOperationException("Routing candidate failed config validation.");
        }
        if (structural && old.Runtime.Config is not null && metrics is not null && coreAnswers)
            await metrics.DrainAsync();

        // Journal first; launcher holds a crashed process until reconciliation restores a complete snapshot.
        await WriteAtomicAsync(RoutingJournalPath, JsonSerializer.Serialize(old));
        try
        {
            await HoldLauncherLocked(ct);
            if (structural)
            {
                await WriteAtomicAsync(options.RuntimeConfigPath, XrayRuntimeConfigBuilder.Serialize(candidate));
                await WriteAtomicAsync(options.StructureHashPath, hash);
                await RestartLocked(hash, ct);
            }
            else
            {
                var instance = ReadTrimmed(InstancePath) ?? throw new InvalidOperationException("Missing launcher instance.");
                if (old.Runtime.Config is null) throw new InvalidOperationException("Missing applied config.");
                if (!clientsOnly && (rulesChanged || !_routingReady))
                    await routingLive!.ReplaceAsync(options.CandidateConfigPath, rules, ct);
                await ApplyUsersLocked(old.Users, nextUsers, XrayRuntimeConfigBuilder.DescribeVlessInbounds(candidate));
                if (ReadTrimmed(InstancePath) != instance) throw new InvalidOperationException("Xray restarted during live change.");
            }
            if (!clientsOnly) await routingLive!.VerifyAsync(rules, ct);
            foreach (var inbound in XrayRuntimeConfigBuilder.DescribeVlessInbounds(candidate))
                if (!await xray.VerifyRoutingUsersAsync(inbound.Tag, inbound.Flow, nextUsers))
                    throw new InvalidOperationException("Xray user state did not match candidate.");
            await WriteAtomicAsync(options.RuntimeConfigPath, XrayRuntimeConfigBuilder.Serialize(candidate));
            await users.SaveAllAsync(nextUsers);
            if (!clientsOnly)
            {
                await WriteAtomicAsync(options.RuntimeTemplatePath, profile.Template!);
                await routingProfiles.SaveAsync(nextProfiles);
                if (manifest is not null)
                    await WriteAtomicAsync(ActiveGeo, JsonSerializer.Serialize(manifest, GeoJson));
                await settings.UpdateAsync(s => s.XrayActiveProfile = profile.Name);
                await WriteAtomicAsync(RoutingHashPath, RuleHash(rules));
                await WriteAtomicAsync(RoutingActivePath, "1");
            }
            File.Delete(HoldPath);
            File.Delete(RoutingJournalPath);
            _routingCatalog = categories;
            _selectedProfile = profile.Name;
            _inbounds = XrayRuntimeConfigBuilder.DescribeVlessInbounds(candidate);
            if (!clientsOnly) _template = profile.Template;
            _lastError = null;
            _routingReady = true;
        }
        catch
        {
            _routingReady = false;
            try
            {
                await RecoverLocked(old);
                _routingReady = old.ActiveMarker is not null;
                SetError("Routing change rolled back.");
            }
            catch { SetError("Routing rollback failed. Startup recovery is required."); }
            throw;
        }
    }

    private async Task ApplyUsersLocked(List<User> oldUsers, List<User> nextUsers, IReadOnlyList<XrayInboundInfo> inbounds)
    {
        var before = oldUsers.Where(u => u.Enabled).ToDictionary(u => XrayUserIdentity.Encode(u, true), StringComparer.Ordinal);
        var after = nextUsers.Where(u => u.Enabled).ToDictionary(u => XrayUserIdentity.Encode(u, true), StringComparer.Ordinal);
        foreach (var (email, user) in before)
            if (!after.ContainsKey(email))
                foreach (var inbound in inbounds)
                    if (!await xray.RemoveUserAsync(user.Id, email, inbound.Tag))
                        throw new InvalidOperationException("Xray user removal failed.");
        foreach (var (email, user) in after)
            if (!before.ContainsKey(email))
                foreach (var inbound in inbounds)
                    if (!await xray.AddRoutingUserAsync(user, inbound.Tag, inbound.Flow))
                        throw new InvalidOperationException("Xray user addition failed.");
    }

    private async Task HoldLauncherLocked(CancellationToken ct)
    {
        var token = Guid.NewGuid().ToString("N");
        await WriteAtomicAsync(HoldPath, token);
        var deadline = DateTime.UtcNow + options.RestartConfirmTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (ReadTrimmed(HoldAckPath) == token) return;
            await Task.Delay(250, ct);
        }
        throw new InvalidOperationException("Launcher did not acknowledge the routing hold.");
    }

    private async Task RestartLocked(string hash, CancellationToken ct)
    {
        var token = Guid.NewGuid().ToString("N");
        await WriteAtomicAsync(RestartPath, token);
        File.Delete(HoldPath);
        var deadline = DateTime.UtcNow + options.RestartConfirmTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (ReadTrimmed(Path.Combine(options.RuntimeDir, "restart.applied")) == token &&
                ReadTrimmed(options.RunningHashPath) == hash && await xray.ProbeAsync()) return;
            await Task.Delay(250, ct);
        }
        throw new InvalidOperationException("Xray restart not confirmed.");
    }

    private async Task RecoverLocked(Journal old)
    {
        await HoldLauncherLocked(CancellationToken.None);
        await users.SaveAllAsync(old.Users);
        await routingProfiles!.SaveAsync(old.Profiles);
        await RestoreFile(ActiveGeo, old.ActiveGeo);
        await RestoreFile(RoutingActivePath, old.ActiveMarker);
        await RestoreFile(RoutingHashPath, old.RuleHash);
        await settings.UpdateAsync(s => s.XrayActiveProfile = old.Selected);
        await RestoreFile(options.RuntimeConfigPath, old.Runtime.Config);
        await RestoreFile(options.RuntimeTemplatePath, old.Runtime.Template);
        await RestoreFile(options.StructureHashPath, old.Runtime.StructureHash);
        if (old.Runtime.StructureHash is not null && old.Runtime.Config is not null)
            await RestartLocked(old.Runtime.StructureHash, CancellationToken.None);
        else
        {
            await WriteAtomicAsync(RestartPath, Guid.NewGuid().ToString("N"));
            File.Delete(HoldPath);
        }
        if (old.ActiveGeo is not null)
            _routingCatalog = (await geoData!.ReadAsync("active.json", CancellationToken.None)).Catalog;
        File.Delete(HoldPath);
        File.Delete(RoutingJournalPath);
        _selectedProfile = old.Selected;
        LoadAppliedSnapshot();
    }

    private static string RuleHash(JsonArray rules) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rules.ToJsonString())));
}
