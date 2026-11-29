#nullable enable

using HPD.Audio.Sip;

namespace HPD.Audio.Sip.Tests;

public sealed class SipMediaEnumTests
{
    [Fact]
    public void SdesMode_DefaultIsOffAndModesAreOrderedByStrictness()
    {
        Assert.Equal(SdesMode.Off, default(SdesMode));
        Assert.Equal([SdesMode.Off, SdesMode.BestEffort, SdesMode.Required], Enum.GetValues<SdesMode>());
    }

    [Fact]
    public void SipHoldStyle_DefaultIsTheRfc3264SendOnlyForm()
    {
        Assert.Equal(SipHoldStyle.SendOnly, default(SipHoldStyle));
        Assert.Equal([SipHoldStyle.SendOnly, SipHoldStyle.LegacyZeroAddress, SipHoldStyle.Inactive], Enum.GetValues<SipHoldStyle>());
    }

    [Fact]
    public void SipSdpFailure_ListsEveryNegotiationFailure()
    {
        Assert.Equal(
            [
                SipSdpFailure.Malformed,
                SipSdpFailure.NoAudio,
                SipSdpFailure.NoCommonCodec,
                SipSdpFailure.CryptoRequired,
                SipSdpFailure.CryptoUnusable,
                SipSdpFailure.AnswerMismatch,
                SipSdpFailure.UnsupportedTransport
            ],
            Enum.GetValues<SipSdpFailure>());
    }

    [Fact]
    public void Assembly_LoadsWithItsPackageName()
    {
        Assert.Equal("HPD.Audio.Sip", typeof(SdesMode).Assembly.GetName().Name);
    }
}
