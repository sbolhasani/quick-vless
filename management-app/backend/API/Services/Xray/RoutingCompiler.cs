using System.Text.Json.Nodes;
using API.Models;

namespace API.Services.Xray;

public static class RoutingCompiler
{
    private static JsonArray ArrayOf(IEnumerable<string> values) =>
        new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    public static JsonObject Apply(JsonObject config, IEnumerable<RoutingProfile> profiles,
        IReadOnlyDictionary<string, RoutingCategory> catalog)
    {
        var tags = XrayRuntimeConfigBuilder.VlessInbounds(config).Select(XrayRuntimeConfigBuilder.TagOf).ToArray();
        if (tags.Length == 0 || tags.Any(string.IsNullOrWhiteSpace) || tags.Distinct().Count() != tags.Length)
            throw new InvalidOperationException("Managed VLESS inbounds must have unique tags.");
        var managed = tags.Select(t => t!).ToArray();
        var outbounds = config["outbounds"] as JsonArray ?? throw new InvalidOperationException("Missing outbounds.");
        foreach (var (tag, protocol) in new[] { ("direct", "freedom"), ("block", "blackhole") })
            if (outbounds.OfType<JsonObject>().Count(o => (string?)o["tag"] == tag) != 1 ||
                !outbounds.OfType<JsonObject>().Any(o => (string?)o["tag"] == tag && (string?)o["protocol"] == protocol))
                throw new InvalidOperationException("Incompatible outbound: " + tag);

        var router = config["routing"] as JsonObject ?? new JsonObject();
        if (router.Any(kv => kv.Key is not ("rules" or "domainStrategy")))
            throw new InvalidOperationException("Custom router settings are not supported in routing profile mode.");
        var preserved = new List<JsonObject>();
        foreach (var item in router["rules"] as JsonArray ?? [])
        {
            if (item is not JsonObject r) throw new InvalidOperationException("Invalid rule.");
            if (IsExact(r, """{"type":"field","inboundTag":["api"],"outboundTag":"api"}""")) continue;
            if (IsExact(r, """{"type":"field","domain":["geosite:category-ads-all"],"outboundTag":"block"}""")) continue;
            if (r["inboundTag"] is JsonArray scoped && scoped.Count > 0 &&
                scoped.All(t => t is JsonValue && (string?)t is string s && s != "api" && !managed.Contains(s)))
            {
                if ((string?)r["outboundTag"] is not string target || string.IsNullOrWhiteSpace(target))
                    throw new InvalidOperationException("Custom routing rule must use a concrete outbound.");
                var copy = (JsonObject)r.DeepClone();
                copy["ruleTag"] = "custom-" + preserved.Count;
                preserved.Add(copy);
            }
            else throw new InvalidOperationException("Custom routing rule overlaps managed inbounds.");
        }

        var rules = new JsonArray();
        void Rule(string tag, string[] inbounds, string? identity, string outbound, string? key = null, IEnumerable<string>? values = null)
        {
            var rule = new JsonObject { ["type"] = "field", ["ruleTag"] = tag,
                ["inboundTag"] = ArrayOf(inbounds), ["outboundTag"] = outbound };
            if (identity is not null) rule["user"] = ArrayOf([identity]);
            if (key is not null) rule[key] = ArrayOf(values!);
            rules.Add(rule);
        }
        Rule("system-api", ["api"], null, "api");
        var normalized = profiles.Select(p => RoutingValidation.Normalize(p, catalog)).OrderBy(p => p.Id, StringComparer.Ordinal).ToArray();
        if (normalized.Count(p => p.Id == "default") != 1 || normalized.Select(p => p.Id).Distinct().Count() != normalized.Length)
            throw new InvalidOperationException("Invalid routing profile IDs.");
        foreach (var p in normalized)
        {
            var identity = XrayUserIdentity.MatchProfile(p.Id);
            void Filters(string prefix, string target, IEnumerable<string> domains, IEnumerable<string> ips, IEnumerable<RoutingCategory> categories)
            {
                var c = categories.ToArray();
                foreach (var (key, values) in new[] {
                    ("domain", domains.Concat(c.SelectMany(x => x.Domains))),
                    ("ip", ips.Concat(c.SelectMany(x => x.Ips))),
                    ("protocol", c.SelectMany(x => x.Protocols))
                })
                {
                    var all = values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                    if (all.Length > 0) Rule(p.Id + "-" + prefix + "-" + key, managed, identity, target, key, all);
                }
            }
            Filters("always", "block", [], [], p.AlwaysBlock.Select(id => catalog[id]));
            if (p.Mode != "disabled")
                Filters("destination", p.Mode == "whitelist" ? "direct" : "block",
                    p.Destinations.Domains.Select(d => "domain:" + d), p.Destinations.Ips,
                    p.Destinations.Categories.Concat(p.Destinations.Countries).Select(id => catalog[id]));
            Rule(p.Id + "-fallback", managed, identity, p.Mode == "whitelist" ? "block" : "direct");
        }
        Rule("managed-unknown", managed, null, "block");
        foreach (var rule in preserved) rules.Add(rule);
        router["rules"] = rules;
        router["domainStrategy"] = "IPOnDemand";
        config["routing"] = router.Parent is null ? router : router.DeepClone();
        foreach (var inbound in XrayRuntimeConfigBuilder.VlessInbounds(config))
            inbound["sniffing"] = JsonNode.Parse("""{"enabled":true,"routeOnly":true,"destOverride":["http","tls","quic"],"metadataOnly":false}""");
        var services = (JsonArray)config["api"]!["services"]!;
        if (!services.Any(s => (string?)s == "RoutingService")) services.Add("RoutingService");
        return config;
    }

    private static bool IsExact(JsonObject actual, string expected) =>
        JsonNode.DeepEquals(actual, JsonNode.Parse(expected));
}
