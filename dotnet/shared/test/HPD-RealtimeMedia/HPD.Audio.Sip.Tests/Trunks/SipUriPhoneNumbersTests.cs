#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip.Tests.Trunks;

/// <summary>
/// The SIP-URI side of telephone numbers (<see cref="SipUriPhoneNumbers.TryGetPhoneNumber"/>). Number parsing, comparison and
/// formatting are <see cref="PhoneNumber"/>'s and tested with it in the calls tests.
/// </summary>
public sealed class SipUriPhoneNumbersTests
{
    [Theory]
    [InlineData("sip:+15551234567@acme.pstn.twilio.com", "+15551234567")]
    [InlineData("sip:15551234567@sip.telnyx.com", "15551234567")]
    [InlineData("sips:+15551234567@sbc.bandwidth.com", "+15551234567")]
    [InlineData("sip:+1-212-555-1212:1234@gateway.com;user=phone", "+12125551212")]
    [InlineData("sip:+358-555-1234567;postd=pp22@foo.com;user=phone", "+3585551234567")]
    [InlineData("sip:+358-555-1234567;isub=1411;postd=pp22@foo.com;user=phone", "+3585551234567")]
    [InlineData("sip:863-1234;phone-context=+1-914-555@gw.example.com;user=phone", "8631234;phone-context=+1914555")]
    [InlineData("sip:1001@pbx.example.com", "1001")]
    [InlineData("sip:*67@pbx.example.com", "*67")]
    [InlineData("tel:+1-201-555-0123", "+12015550123")]
    [InlineData("tel:7042;phone-context=example.com", "7042;phone-context=example.com")]
    [InlineData("tel:863-1234;phone-context=+1-914-555", "8631234;phone-context=+1914555")]
    [InlineData("tel:+1-201-555-0123;ext=12", "+12015550123;ext=12")]
    public void TryGetPhoneNumber_ReadsTelAndUserPhone(string uri, string expected)
    {
        Assert.True(SipUri.Parse(uri).TryGetPhoneNumber(out PhoneNumber? number));
        Assert.Equal(expected, number.ToString());
    }

    [Theory]
    [InlineData("sip:alice@example.com")]
    [InlineData("sip:anonymous@anonymous.invalid")]
    [InlineData("sip:example.com")]
    [InlineData("sip:bad@example.com")]
    [InlineData("mailto:alice@example.com")]
    [InlineData("tel:7042;phone-context=-bad-.com")]
    [InlineData("tel:7042;ext=abc")]
    public void TryGetPhoneNumber_RefusesNamesAndBadParameters(string uri)
    {
        Assert.False(SipUri.Parse(uri).TryGetPhoneNumber(out _));
    }

    [Fact]
    public void TryGetPhoneNumber_RefusesNull()
    {
        SipUri? none = null;
        Assert.False(none.TryGetPhoneNumber(out _));
    }

    [Fact]
    public void TryGetPhoneNumber_HexLocalDigitsNeedUserPhone()
    {
        Assert.False(SipUri.Parse("sip:ab12@pbx.example.com").TryGetPhoneNumber(out _));
        Assert.True(SipUri.Parse("sip:ab12;phone-context=example.com@pbx.example.com;user=phone").TryGetPhoneNumber(out PhoneNumber? number));
        Assert.Equal("AB12", number.Digits);
    }

    [Fact]
    public void TryGetPhoneNumber_TelAndSipFormsOfOneNumberMatch()
    {
        Assert.True(SipUri.Parse("tel:+1-555-123-4567").TryGetPhoneNumber(out PhoneNumber? tel));
        Assert.True(SipUri.Parse("sip:15551234567@sip.telnyx.com").TryGetPhoneNumber(out PhoneNumber? sip));
        Assert.True(tel.Matches(sip));
        Assert.Equal(PhoneNumber.Parse("+15551234567"), tel);
    }
}
