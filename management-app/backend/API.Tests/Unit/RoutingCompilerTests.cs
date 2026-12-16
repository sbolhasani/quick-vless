using System.Text.Json.Nodes;
using API.Models;
using API.Services.Xray;
using Xunit;

namespace API.Tests.Unit;

public sealed class RoutingCompilerTests
{
    [Fact]
    public void DefaultAndEmptyWhitelistAreIsolated()
    {
        var id = Guid.NewGuid().ToString();
        var config = JsonNode.Parse("""{"inbounds":[{"tag":"v","protocol":"vless"}],"outbounds":[{"tag":"direct","protocol":"freedom"},{"tag":"block","protocol":"blackhole"}]}""")!.AsObject();
        config = XrayRuntimeConfigBuilder.Build(config, [], 10085, true);
        RoutingCompiler.Apply(config, [RoutingProfile.Default, new(id,"Restricted","whitelist",RoutingDestinations.Empty,[])],
            new Dictionary<string,RoutingCategory>());
        var rules = config["routing"]!["rules"]!.AsArray();
        Assert.Equal("system-api", (string?)rules[0]!["ruleTag"]);
        Assert.Contains(rules, r => (string?)r!["ruleTag"] == id + "-fallback" && (string?)r["outboundTag"] == "block");
        Assert.Contains(rules, r => (string?)r!["ruleTag"] == "default-fallback" && (string?)r["outboundTag"] == "direct");
        Assert.Equal("managed-unknown", (string?)rules[^1]!["ruleTag"]);
    }
}
