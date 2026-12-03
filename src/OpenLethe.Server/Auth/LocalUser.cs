namespace OpenLethe.Server.Auth;

/// The single account this server runs as.
///
/// There is no login, no password and no Discord: the machine is the credential. The /auth/*
/// endpoint SHAPES the closed-source client plugin calls are kept (see AuthEndpoints), and each
/// of them hands back a JWT for this one account, so the plugin needs no changes.
public sealed class LocalUser(string id, string name, string avatar)
{
    /// The account's Username and the token's `sub`. Stable for the life of the installation.
    public string Id { get; } = id;

    /// Display name claim; purely cosmetic (the game shows the local profile, not this).
    public string Name { get; } = name;

    /// Avatar string claim. The client never fetches it from us (there is no avatar endpoint).
    public string Avatar { get; } = avatar;

    /// LocalUser:Id / LocalUser:Name / LocalUser:Avatar, all optional.
    public static LocalUser FromConfiguration(IConfiguration cfg)
    {
        static string Pick(IConfiguration c, string key, string fallback) =>
            string.IsNullOrWhiteSpace(c[key]) ? fallback : c[key]!.Trim();

        return new LocalUser(
            Pick(cfg, "LocalUser:Id", "local"),
            Pick(cfg, "LocalUser:Name", "Dante"),
            Pick(cfg, "LocalUser:Avatar", "local.png"));
    }
}
