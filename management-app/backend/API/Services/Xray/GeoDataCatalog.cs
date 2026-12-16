using System.Text.Json;
using System.Security.Cryptography;
using API.Models;

namespace API.Services.Xray;

public sealed class GeoDataCatalog(IConfiguration configuration)
{
    public string DirectoryPath { get; } = configuration["Xray:GeoDataDir"] ?? "/usr/share/xray/routing";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public sealed record Entry(string Logical, string Source, string Release, string Sha256, long Size, string[] Tags, string Physical);
    public sealed record Manifest(int SchemaVersion, string Generation, Entry[] Files, string StagedUtc);
    public async Task<(Manifest Manifest, IReadOnlyDictionary<string, RoutingCategory> Catalog)> ReadAsync(string marker, CancellationToken ct)
    {
        if (marker is not ("active.json" or "ready.json")) throw new ArgumentException("Invalid GeoData marker.");
        await using var stream = File.OpenRead(Path.Combine(DirectoryPath, marker));
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("GeoData manifest too large.");
        var manifest = await JsonSerializer.DeserializeAsync<Manifest>(stream, Json, ct)
            ?? throw new InvalidDataException("Missing GeoData manifest.");
        var expected = new[] { "geoip.dat", "geosite.dat", "security.dat", "security-ip.dat", "geoip-full.dat" };
        if (manifest.SchemaVersion != 1 || !Hex(manifest.Generation) || manifest.Files.Length != expected.Length ||
            !expected.All(name => manifest.Files.Count(f => f.Logical == name) == 1))
            throw new InvalidDataException("Invalid GeoData generation.");
        var categories = new Dictionary<string, RoutingCategory>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            var country = file.Logical == "geoip-full.dat";
            var domain = file.Logical is "geosite.dat" or "security.dat";
            var source = country ? "XTLS" : "Chocolate4U";
            if (file.Source != source || !Hex(file.Sha256) ||
                file.Physical != Path.GetFileNameWithoutExtension(file.Logical) + "." + manifest.Generation + ".dat")
                throw new InvalidDataException("Invalid GeoData file reference.");
            await using var data = File.OpenRead(Path.Combine(DirectoryPath, file.Physical));
            if (data.Length != file.Size || data.Length is <= 0 or > 134217728 ||
                Convert.ToHexStringLower(await SHA256.HashDataAsync(data, ct)) != file.Sha256)
                throw new InvalidDataException("GeoData file verification failed.");
            foreach (var tag in file.Tags)
            {
                if (!IsValidTag(tag, domain))
                    throw new InvalidDataException("Invalid GeoData category tag.");
                var id = source.ToLowerInvariant() + ":" + Path.GetFileNameWithoutExtension(file.Logical) + ":" + tag;
                var match = "ext:routing/" + file.Physical + ":" + tag;
                categories.Add(id, new RoutingCategory(id, tag, source, file.Logical, domain ? [match] : [], domain ? [] : [match], [], country));
            }
        }
        categories.Add("xray:protocol:bittorrent", new("xray:protocol:bittorrent","BitTorrent","Xray Core","Protocol detection",[],[],["bittorrent"]));
        return (manifest, categories);
    }

    // GeoSite codes include geolocation-!cn; GeoIP codes include in-cn@ctcc.
    // In GeoSite expressions @ introduces an attribute, not a literal tag.
    internal static bool IsValidTag(string? tag, bool domains) => tag is { Length: > 0 and <= 256 } &&
        tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '!' || (!domains && c == '@'));

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
