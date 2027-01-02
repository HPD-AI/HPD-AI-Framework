namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

/// <summary>
/// The capability that every AppContainer of ours has and no other. What an administrator opens once for it is open to our sandboxes
/// and not to the other apps of the machine, which use AppContainers too.
/// </summary>
internal static class WindowsSandboxCapability
{
    public static string Value { get; } = Derive("hpdSandbox");

    [SupportedOSPlatform("windows")]
    public static SecurityIdentifier Sid => new(Value);

    /// <summary>
    /// The one that only those of this account have too, for what one account opens and takes back: neither sees whether the other still needs it,
    /// and Windows makes one entry of two that are the same.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static string ValueOfThisUser
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return Derive($"hpdSandbox-{identity.User!.Value}");
        }
    }

    [SupportedOSPlatform("windows")]
    public static SecurityIdentifier OfThisUser => new(ValueOfThisUser);

    /// <summary>Every AppContainer, which is what Windows itself names on its own folders.</summary>
    [SupportedOSPlatform("windows")]
    public static SecurityIdentifier EveryAppContainer => new("S-1-15-2-1");

    /// <summary>A capability's identifier is made of its name, in capital letters, the same on every machine.</summary>
    internal static string Derive(string name)
    {
        byte[] hash = SHA256.HashData(Encoding.Unicode.GetBytes(name.ToUpperInvariant()));
        var text = new StringBuilder("S-1-15-3-1024");
        for (int i = 0; i < hash.Length; i += 4)
            text.Append('-').Append(BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(i)));
        return text.ToString();
    }
}
