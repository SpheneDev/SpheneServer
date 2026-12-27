namespace SpheneShared.Utils;

/// <summary>
/// GIF capability policy: service on AND (public release OR beta flag) AND a provider key - flag and key ship together.
/// Honest boundary: a modified client could still encode a GIF reference as text; the gate controls capability,
/// not ciphertext.
/// </summary>
public static class GifAccessPolicy
{
    /// <summary>Effective GIF access for a connecting user.</summary>
    public static bool CanUse(bool serviceEnabled, bool publicEnabled,
        bool betaEnabled, string apiKey)
        => serviceEnabled
            && (publicEnabled || betaEnabled)
            && !string.IsNullOrEmpty(apiKey);
}
