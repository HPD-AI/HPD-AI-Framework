#nullable enable

using Xunit;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>SASLprep (RFC 4013) against the examples in RFC 4013 section 3 and RFC 5769 section 2.4.</summary>
public sealed class StunSaslPrepTests
{
    [Theory]
    [InlineData("I­X", "IX")]          // SOFT HYPHEN mapped to nothing
    [InlineData("user", "user")]            // no transformation
    [InlineData("USER", "USER")]            // case preserved
    [InlineData("ª", "a")]             // NFKC
    [InlineData("Ⅸ", "IX")]            // NFKC
    [InlineData("a b", "a b")]         // non-ASCII space mapped to SPACE
    [InlineData("The­MªtrⅨ", "TheMatrIX")] // RFC 5769 section 2.4
    [InlineData("ا1ب", "ا1ب")] // right-to-left, starts and ends with RandAL
    public void TryPrepare_MapsAndNormalizes(string input, string expected)
    {
        Assert.True(StunSaslPrep.TryPrepare(input, out string prepared));
        Assert.Equal(expected, prepared);
    }

    [Theory]
    [InlineData("\u0007")]                  // ASCII control (C.2.1)
    [InlineData("a\u0085b")]                // non-ASCII control (C.2.2)
    [InlineData("a")]                 // private use (C.3)
    [InlineData("a﷐")]                 // non-character (C.4)
    [InlineData("a\uD800b")]                // lone surrogate (C.5)
    [InlineData("a‎b")]                // LEFT-TO-RIGHT MARK (C.8)
    [InlineData("ا1")]            // RFC 4013 section 3: must end with RandAL
    [InlineData("اaب")]           // RandAL mixed with a left-to-right letter
    public void TryPrepare_RefusesProhibitedOutput(string input)
    {
        Assert.False(StunSaslPrep.TryPrepare(input, out _));
    }

    [Fact]
    public void CreateLongTermCredentialKey_PreparesThePassword()
    {
        byte[] raw = TurnAllocationMessage.CreateLongTermCredentialKey("u", "r", "The­MªtrⅨ");
        byte[] prepared = TurnAllocationMessage.CreateLongTermCredentialKey("u", "r", "TheMatrIX");
        Assert.Equal(prepared, raw);
    }

    [Fact]
    public void CreateLongTermCredentialKey_RefusesAProhibitedPassword()
    {
        Assert.Throws<ArgumentException>(() => TurnAllocationMessage.CreateLongTermCredentialKey("u", "r", "pa\u0007ss"));
    }
}
