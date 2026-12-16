using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Xray.App.Router.Command;

namespace API.Tests.Integration;

public sealed class XrayCoreFactAttribute : FactAttribute
{
    public XrayCoreFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("XRAY_TEST_BINARY")))
            Skip = "Set XRAY_TEST_BINARY to the pinned Xray executable.";
    }
}

public sealed class RoutingCompatibilityTests
{
    private const string Restricted = "00000000-0000-4000-8000-000000000001:00000000-0000-4000-8000-000000000002@restricted";
    private const string Default = "00000000-0000-4000-8000-000000000003:00000000-0000-4000-8000-000000000004@default";

    [XrayCoreFact]
    public async Task ReplacesRoutingAndGeoDataWithoutRestartAndRollsBack()
    {
        var binary = Path.GetFullPath(Environment.GetEnvironmentVariable("XRAY_TEST_BINARY")!);
        var work = Directory.CreateTempSubdirectory("routing-spike-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        Process? core = null;
        try
        {
            var version = await Run(binary, work.FullName, ct, "version");
            Assert.Equal(0, version.Code);
            Assert.StartsWith("Xray 26.11.9 ", version.Output);
            foreach (var (generation, domain, ip) in new[] { ("old", "old.invalid", (byte)10), ("new", "new.invalid", (byte)20) })
            {
                File.WriteAllBytes(Path.Combine(work.FullName, "site." + generation + ".dat"), GeoDataFixture.Site(domain));
                File.WriteAllBytes(Path.Combine(work.FullName, "ip." + generation + ".dat"), GeoDataFixture.Ip(ip));
            }

            var api = FreePort();
            var vless = FreePort();
            while (api == vless) vless = FreePort();
            var config = JsonNode.Parse("""
            {"log":{"loglevel":"warning"},
             "api":{"tag":"api","services":["RoutingService","HandlerService","StatsService"]},
             "inbounds":[
              {"tag":"api","listen":"127.0.0.1","protocol":"dokodemo-door","settings":{"address":"127.0.0.1"}},
              {"tag":"vless-in","listen":"127.0.0.1","protocol":"vless",
               "settings":{"decryption":"none","clients":[{"id":"00000000-0000-4000-8000-000000000002","email":"00000000-0000-4000-8000-000000000001:00000000-0000-4000-8000-000000000002@restricted"}]},
               "sniffing":{"enabled":true,"routeOnly":true,"destOverride":["http","tls","quic"],"metadataOnly":false}}],
             "outbounds":[{"tag":"direct","protocol":"freedom"},{"tag":"block","protocol":"blackhole"}]}
            """)!.AsObject();
            config["inbounds"]![0]!["port"] = api;
            config["inbounds"]![1]!["port"] = vless;
            config["routing"] = Router("old");
            var path = Path.Combine(work.FullName, "config.json");
            File.WriteAllText(path, config.ToJsonString());
            var validation = await Run(binary, work.FullName, ct, "run", "-test", "-config", path);
            Assert.True(validation.Code == 0, validation.Output);

            core = Process.Start(StartInfo(binary, work.FullName, false, "run", "-config", path))!;
            var pid = core.Id;
            using var channel = GrpcChannel.ForAddress("http://127.0.0.1:" + api);
            var client = new RoutingService.RoutingServiceClient(channel);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (true)
            {
                try { await client.ListRuleAsync(new(), deadline: DateTime.UtcNow.AddSeconds(1), cancellationToken: ct); break; }
                catch (RpcException) when (!core.HasExited && DateTime.UtcNow < deadline)
                { await Task.Delay(100, ct); }
            }

            async Task Replace(string generation, bool duplicate = false)
            {
                config["routing"] = Router(generation, duplicate);
                File.WriteAllText(path, config.ToJsonString());
                var result = await Run(binary, work.FullName, ct, "api", "adrules", "-s", "127.0.0.1:" + api, "-t", "10", path);
                Assert.True(duplicate ? result.Code != 0 : result.Code == 0, result.Output);
            }

            async Task AssertGeneration(bool oldBlocked)
            {
                var rules = await client.ListRuleAsync(new(), deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
                Assert.Equal(new[] { "system-api", "restricted-domain", "restricted-ip", "restricted-fallback", "default-fallback", "unknown" },
                    rules.Rules.Select(r => r.RuleTag));
                var a = oldBlocked ? "block" : "direct";
                var b = oldBlocked ? "direct" : "block";
                async Task Route(string inbound, string identity, string domain, byte ip, string expected)
                {
                    var request = new TestRouteRequest { RoutingContext = new RoutingContext
                    {
                        InboundTag = inbound, User = identity, TargetDomain = domain, TargetPort = 443,
                        TargetIps = { ByteString.CopyFrom(192, 0, 2, ip) }
                    } };
                    var response = await client.TestRouteAsync(request, deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: ct);
                    Assert.Equal(expected, response.OutboundTag);
                }
                await Route("vless-in", Restricted, "old.invalid", 99, a);
                await Route("vless-in", Restricted, "new.invalid", 99, b);
                await Route("vless-in", Restricted, "", 10, a);
                await Route("vless-in", Restricted, "", 20, b);
                await Route("vless-in", Default, "old.invalid", 10, "direct");
                await Route("vless-in", Restricted + "-suffix", "old.invalid", 10, "block");
                await Route("vless-in", "", "", 99, "block");
                await Route("api", "", "", 99, "api");
                Assert.False(core.HasExited);
                Assert.Equal(pid, core.Id);
            }

            await AssertGeneration(true);
            await Replace("new");
            await AssertGeneration(false);
            await Replace("old", duplicate: true);
            await AssertGeneration(false);
            await Replace("old");
            await AssertGeneration(true);
        }
        finally
        {
            if (core is not null)
            {
                if (!core.HasExited) core.Kill(entireProcessTree: true);
                await core.WaitForExitAsync();
                core.Dispose();
            }
            work.Delete(true);
        }
    }

    private static JsonObject Router(string generation, bool duplicate = false)
    {
        var rules = new JsonArray();
        void Rule(string tag, string inbound, string outbound, string? identity = null, string? key = null, string? value = null)
        {
            var r = new JsonObject { ["type"] = "field", ["ruleTag"] = tag,
                ["inboundTag"] = JsonSerializer.SerializeToNode(new[] { inbound }), ["outboundTag"] = outbound };
            if (identity is not null) r["user"] = JsonSerializer.SerializeToNode(new[] { identity });
            if (key is not null) r[key] = JsonSerializer.SerializeToNode(new[] { value });
            rules.Add(r);
        }
        const string restricted = "regexp:^[0-9a-f-]+:[0-9a-f-]+@restricted$";
        const string def = "regexp:^[0-9a-f-]+:[0-9a-f-]+@default$";
        Rule("system-api", "api", "api");
        Rule("restricted-domain", "vless-in", "block", restricted, "domain", "ext:site." + generation + ".dat:SPIKE");
        Rule("restricted-ip", "vless-in", "block", restricted, "ip", "ext:ip." + generation + ".dat:SPIKE");
        Rule("restricted-fallback", "vless-in", "direct", restricted);
        Rule("default-fallback", "vless-in", "direct", def);
        Rule("unknown", "vless-in", "block");
        if (duplicate) rules.Add(rules[0]!.DeepClone());
        return new JsonObject { ["domainStrategy"] = "IPOnDemand", ["rules"] = rules };
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    private static ProcessStartInfo StartInfo(string binary, string directory, bool redirect, params string[] args)
    {
        var start = new ProcessStartInfo(binary)
        {
            UseShellExecute = false, RedirectStandardOutput = redirect, RedirectStandardError = redirect
        };
        start.Environment["XRAY_LOCATION_ASSET"] = directory;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private static async Task<(int Code, string Output)> Run(string binary, string directory, CancellationToken ct, params string[] args)
    {
        using var process = Process.Start(StartInfo(binary, directory, true, args))!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await output + await error);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
