using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Xray.Common.Geodata;

namespace API.Services.Xray;

public sealed class GeoDataStager(GeoDataCatalog catalog, HttpClient http)
{
    private const long MaxFileSize = 128 * 1024 * 1024;
    private const string Chocolate = "https://raw.githubusercontent.com/Chocolate4U/Iran-v2ray-rules/";
    private const string Xtls = "https://github.com/XTLS/Xray-rules-dat/releases/download/";
    private static readonly string[] ChocolateFiles = ["geoip.dat", "geosite.dat", "security.dat", "security-ip.dat"];
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com", "raw.githubusercontent.com", "github.com",
        "release-assets.githubusercontent.com", "objects.githubusercontent.com"
    };

    public async Task StageAsync(CancellationToken ct)
    {
        var directory = catalog.DirectoryPath;
        Directory.CreateDirectory(directory);
        var ready = Path.Combine(directory, "ready.json");
        if (File.Exists(ready)) return;
        var work = Path.Combine(directory, ".stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var metadata = Path.Combine(work, "metadata.json");
            await FetchAsync(new("https://api.github.com/repos/Chocolate4U/Iran-v2ray-rules/branches/release"), metadata, 4 * 1024 * 1024, ct);
            using var branch = JsonDocument.Parse(await File.ReadAllTextAsync(metadata, ct));
            var commit = branch.RootElement.GetProperty("commit").GetProperty("sha").GetString()!;
            if (!Regex.IsMatch(commit, @"\A[0-9a-f]{40}\z")) throw new InvalidDataException("Invalid upstream commit.");
            await FetchAsync(new("https://api.github.com/repos/XTLS/Xray-rules-dat/releases/latest"), metadata, 4 * 1024 * 1024, ct);
            using var release = JsonDocument.Parse(await File.ReadAllTextAsync(metadata, ct));
            var tag = release.RootElement.GetProperty("tag_name").GetString()!;
            if (!Regex.IsMatch(tag, @"\A[0-9A-Za-z_.-]+\z") || tag is "." or "..")
                throw new InvalidDataException("Invalid upstream release tag.");
            var asset = release.RootElement.GetProperty("assets").EnumerateArray().Single(a => a.GetProperty("name").GetString() == "geoip-full.dat");

            // Skip unchanged upstream generations before downloading large DAT files.
            var active = Path.Combine(directory, "active.json");
            if (File.Exists(active))
            {
                try
                {
                    var (old, _) = await catalog.ReadAsync("active.json", ct);
                    if (old.Files.All(f => f.Release == (f.Source == "XTLS" ? tag : commit))) return;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException) { /* Restage damaged data. */ }
            }

            var entries = new List<GeoDataCatalog.Entry>();
            foreach (var name in ChocolateFiles.Append("geoip-full.dat"))
            {
                var country = name == "geoip-full.dat";
                var url = country ? Xtls + tag + "/" + name : Chocolate + commit + "/" + name;
                var file = Path.Combine(work, name);
                var (hash, size) = await FetchAsync(new(url), file, MaxFileSize, ct);
                if (country)
                {
                    if (asset.GetProperty("digest").GetString() != "sha256:" + hash || asset.GetProperty("size").GetInt64() != size)
                        throw new InvalidDataException("XTLS asset checksum/size mismatch.");
                }
                else
                {
                    var checksum = Path.Combine(work, "checksum");
                    await FetchAsync(new(url + ".sha256sum"), checksum, 4096, ct);
                    var expected = (await File.ReadAllTextAsync(checksum, ct)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (!string.Equals(expected, hash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Chocolate4U checksum mismatch.");
                }
                using var data = File.OpenRead(file);
                string[] tags;
                try { tags = ReadTags(data, name is "geosite.dat" or "security.dat"); }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException($"Invalid GeoData catalog in {name}: {ex.Message}", ex);
                }
                entries.Add(new(name, country ? "XTLS" : "Chocolate4U", country ? tag : commit, hash, size, tags, ""));
            }

            var generation = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(string.Concat(entries.Select(e => e.Sha256)))));
            var files = entries.Select(e => e with { Physical = Path.GetFileNameWithoutExtension(e.Logical) + "." + generation + ".dat" }).ToArray();
            foreach (var entry in files)
            {
                var target = Path.Combine(directory, entry.Physical);
                if (File.Exists(target))
                {
                    await using var data = File.OpenRead(target);
                    if (Convert.ToHexStringLower(await SHA256.HashDataAsync(data, ct)) != entry.Sha256)
                        throw new InvalidDataException("Existing immutable GeoData file is corrupted.");
                }
                else File.Move(Path.Combine(work, entry.Logical), target);
                MakeReadable(target);
            }
            var manifest = new GeoDataCatalog.Manifest(1, generation, files, DateTimeOffset.UtcNow.ToString("O"));
            var marker = Path.Combine(work, "ready.json");
            await using (var stream = File.Create(marker))
            {
                await JsonSerializer.SerializeAsync(stream, manifest, Json, ct);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }
            MakeReadable(marker);
            ct.ThrowIfCancellationRequested();
            File.Move(marker, ready);
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    // Both upstream lists contain repeated field 1 entries. Decode one entry
    // at a time with the existing protobuf runtime, not a custom wire parser.
    public static string[] ReadTags(Stream data, bool domains)
    {
        using var input = new CodedInputStream(data, leaveOpen: true);
        var tags = new SortedSet<string>(StringComparer.Ordinal);
        uint field;
        while ((field = input.ReadTag()) != 0)
        {
            if (field != 10) { input.SkipLastField(); continue; }
            string code;
            int count;
            if (domains)
            {
                var entry = new GeoSite();
                input.ReadMessage(entry);
                code = entry.Code;
                count = entry.Domain.Count;
            }
            else
            {
                var entry = new GeoIP();
                input.ReadMessage(entry);
                code = entry.Code;
                count = entry.Cidr.Count;
            }
            code = code.ToLowerInvariant();
            if (!GeoDataCatalog.IsValidTag(code, domains))
                throw new InvalidDataException($"Invalid DAT entry tag (length {code.Length}): {JsonSerializer.Serialize(code[..Math.Min(code.Length, 256)])}.");
            if (count == 0) throw new InvalidDataException($"Empty DAT entry: {code}.");
            if (!tags.Add(code)) throw new InvalidDataException($"Duplicate DAT entry: {code}.");
            if (tags.Count > 20000) throw new InvalidDataException("Too many DAT entries.");
        }
        if (tags.Count == 0) throw new InvalidDataException("Empty DAT catalog.");
        return tags.ToArray();
    }

    private async Task<(string Hash, long Size)> FetchAsync(Uri uri, string path, long limit, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                using var response = await GetAsync(uri, timeout.Token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > limit)
                    throw new InvalidDataException("GeoData download too large.");
                await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
                await using var output = File.Create(path);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[65536];
                long size = 0;
                int count;
                while ((count = await source.ReadAsync(buffer.AsMemory(), timeout.Token)) > 0)
                {
                    size += count;
                    if (size > limit) throw new InvalidDataException("GeoData download too large.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                }
                if (size == 0) throw new InvalidDataException("Empty GeoData download.");
                await output.FlushAsync(timeout.Token);
                output.Flush(flushToDisk: true);
                return (Convert.ToHexStringLower(hash.GetHashAndReset()), size);
            }
            catch (Exception ex) when (attempt < 2 && !ct.IsCancellationRequested &&
                ex is HttpRequestException or IOException or OperationCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct);
            }
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken ct)
    {
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !Hosts.Contains(uri.Host) || uri.Port != 443 || uri.UserInfo.Length != 0)
                throw new InvalidDataException("Unapproved GeoData URL.");
            var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;
            using (response)
                uri = new Uri(uri, response.Headers.Location ?? throw new InvalidDataException("Missing redirect location."));
        }
        throw new InvalidDataException("Too many GeoData redirects.");
    }

    private static void MakeReadable(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    }
}
