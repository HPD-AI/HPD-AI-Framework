#nullable enable

using System.Text.RegularExpressions;

namespace HPD.Media.Architecture.Tests;

/// <summary>
/// The scripted SIP peer in <c>test/HPD-RealtimeMedia/Shared/Sip</c> is an independent oracle: interop and
/// misbehaving-peer tests compare the SIP stack against it, so it must never use the stack itself.
/// </summary>
public sealed partial class SipOracleIndependenceTests
{
    [Fact]
    public void SharedSipOracle_NeverReferencesTheSipStack()
    {
        DirectoryInfo oracle = FindOracleDirectory();
        string[] files = Directory.EnumerateFiles(oracle.FullName, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Contains(files, static file => Path.GetFileName(file) == "ScriptedSipPeer.cs");
        Assert.Contains(files, static file => Path.GetFileName(file) == "SipWireMessage.cs");
        string[] violations = files
            .Where(static file => SipStackNamespace().IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(oracle.FullName, file))
            .ToArray();

        Assert.True(violations.Length == 0, $"The SIP oracle must not mention HPD.Media.Sip: {string.Join(", ", violations)}.");
    }

    [Fact]
    public void SipStackNamespacePattern_MatchesOnlyTheStack()
    {
        Assert.Matches(SipStackNamespace(), "using HPD.Media.Sip;");
        Assert.Matches(SipStackNamespace(), "global::HPD.Media.Sip.SipStack");
        Assert.Matches(SipStackNamespace(), "namespace HPD.Media.Sip.Tests;");
        Assert.DoesNotMatch(SipStackNamespace(), "namespace HPD.Media.Tests.Shared.Sip;");
        Assert.DoesNotMatch(SipStackNamespace(), "using HPD.Media.Sipx;");
    }

    [GeneratedRegex(@"\bHPD\s*\.\s*Media\s*\.\s*Sip\b")]
    private static partial Regex SipStackNamespace();

    private static DirectoryInfo FindOracleDirectory()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = new DirectoryInfo(Path.Combine(
                current.FullName,
                "dotnet",
                "shared",
                "test",
                "HPD-RealtimeMedia",
                "Shared",
                "Sip"));
            if (candidate.Exists)
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate test/HPD-RealtimeMedia/Shared/Sip.");
    }
}
