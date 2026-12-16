using System.Text.Json;
using API.Models;

namespace API.Storage;

public sealed class RoutingProfileRepository(IConfiguration config)
{
    public string PathName { get; } = config["Storage:RoutingProfilesPath"] ??
        Path.Combine(Path.GetDirectoryName(config["Storage:UsersPath"] ?? "/data/users.json")!, "routing_profiles.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private sealed record Document(int SchemaVersion, RoutingProfile[] Profiles);

    public async Task<RoutingProfile[]> ReadAsync()
    {
        if (!File.Exists(PathName)) return [RoutingProfile.Default];
        await using var stream = File.OpenRead(PathName);
        var doc = await JsonSerializer.DeserializeAsync<Document>(stream, Json);
        if (doc is null || doc.SchemaVersion != 1 || doc.Profiles is null ||
            doc.Profiles.Count(p => p.Id == "default") != 1 ||
            doc.Profiles.Select(p => p.Id).Distinct().Count() != doc.Profiles.Length)
            throw new InvalidDataException("Invalid routing profile store.");
        return doc.Profiles;
    }

    // Writes are serialized by XrayRuntime, including reference validation.
    public async Task SaveAsync(IEnumerable<RoutingProfile> profiles)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(PathName))!);
        var temp = PathName + ".tmp";
        await using (var stream = File.Create(temp))
        {
            await JsonSerializer.SerializeAsync(stream, new Document(1, profiles.ToArray()), Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, PathName, overwrite: true);
    }
}
