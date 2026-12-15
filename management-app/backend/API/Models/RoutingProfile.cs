using System.Net;
using API.Services.Xray;

namespace API.Models;

public sealed record RoutingDestinations(string[] Domains, string[] Ips, string[] Countries, string[] Categories)
{
    public static RoutingDestinations Empty => new([], [], [], []);
}

public sealed record RoutingProfile(string Id, string Name, string Mode, RoutingDestinations Destinations, string[] AlwaysBlock)
{
    public static RoutingProfile Default => new("default", "Default", "disabled", RoutingDestinations.Empty, []);
}

public sealed record RoutingCategory(string Id, string Name, string Source, string File,
    string[] Domains, string[] Ips, string[] Protocols, bool Country = false);

public static class RoutingValidation
{
    public static RoutingProfile Normalize(RoutingProfile p, IReadOnlyDictionary<string, RoutingCategory> catalog)
    {
        if (!XrayUserIdentity.IsProfileId(p.Id) || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 100 ||
            (p.Id == "default" && p.Name != "Default") ||
            p.Mode is not ("disabled" or "blocklist" or "whitelist"))
            throw new ArgumentException("Invalid routing profile.");
        if (p.Destinations is null) throw new ArgumentException("Missing destinations.");
        var d = p.Destinations;
        var domains = Clean(d.Domains, s =>
        {
            var host = new System.Globalization.IdnMapping().GetAscii(s.TrimEnd('.')).ToLowerInvariant();
            if (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.Contains('.'))
                throw new ArgumentException("Invalid domain.");
            return host;
        });
        var ips = Clean(d.Ips, s =>
        {
            var parts = s.Split('/');
            if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var ip) ||
                (parts.Length == 2 && (!int.TryParse(parts[1], out var bits) ||
                    bits < 0 || bits > (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128))))
                throw new ArgumentException("Invalid IP or CIDR.");
            return parts.Length == 1 ? ip.ToString() : $"{ip}/{int.Parse(parts[1])}";
        });
        string Category(string id, bool country)
        {
            if (!catalog.TryGetValue(id, out var c) || c.Country != country)
                throw new ArgumentException("Unknown routing category: " + id);
            return id;
        }
        return p with {
            Name = p.Name.Trim(),
            Destinations = new(domains, ips, Clean(d.Countries, s => Category(s, true)),
                Clean(d.Categories, s => Category(s, false))),
            AlwaysBlock = Clean(p.AlwaysBlock, s => Category(s, false))
        };
    }

    private static string[] Clean(string[]? values, Func<string,string> normalize)
    {
        if (values is null || values.Length > 500 || values.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 512))
            throw new ArgumentException("Invalid routing filter list.");
        return values.Select(s => normalize(s.Trim())).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }
}
