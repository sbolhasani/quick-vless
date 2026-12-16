using API.Models;

namespace API.Services.Xray;

public sealed record XrayIdentity(string UserId, string Secret, string ProfileId);

public static class XrayUserIdentity
{
    public const string DefaultProfile = "default";

    public static bool IsCanonicalGuid(string? value) =>
        Guid.TryParseExact(value, "D", out var id) && id.ToString("D") == value;

    public static bool IsProfileId(string? value) => value == DefaultProfile || IsCanonicalGuid(value);

    public static string Encode(User user, bool enabled)
    {
        if (!enabled) return user.Secret;
        var profile = user.RoutingProfileId ?? DefaultProfile;
        if (!IsCanonicalGuid(user.Id) || !IsCanonicalGuid(user.Secret) || !IsProfileId(profile))
            throw new InvalidOperationException("Invalid canonical Xray user identity.");
        return $"{user.Id}:{user.Secret}@{profile}";
    }

    public static bool TryParse(string email, out XrayIdentity identity)
    {
        identity = null!;
        var colon = email.IndexOf(':');
        var at = email.IndexOf('@');
        if (colon <= 0 || at <= colon || at == email.Length - 1) return false;
        var id = email[..colon];
        var secret = email[(colon + 1)..at];
        var profile = email[(at + 1)..];
        if (!IsCanonicalGuid(id) || !IsCanonicalGuid(secret) || !IsProfileId(profile)) return false;
        identity = new(id, secret, profile);
        return true;
    }

    public static string MatchProfile(string profile)
    {
        if (!IsProfileId(profile)) throw new ArgumentException("Invalid profile ID.");
        const string uuid = "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}";
        return $"regexp:^{uuid}:{uuid}@{profile}$";
    }
}
