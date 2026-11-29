#nullable enable

using HPD.Media.Sip;

namespace HPD.Audio.Sip.Tests.Trunks;

public sealed class SipPhoneNumberTests
{
    [Theory]
    [InlineData("+15551234567", "+15551234567", true)]
    [InlineData("15551234567", "15551234567", false)]
    [InlineData("+1 (555) 123-4567", "+15551234567", true)]
    [InlineData("+1.555.123.4567", "+15551234567", true)]
    [InlineData("  +44 20 7946 0958 ", "+442079460958", true)]
    [InlineData("tel:+1-201-555-0123", "+12015550123", true)]
    [InlineData("TEL:+1-201-555-0123", "+12015550123", true)]
    [InlineData("1001", "1001", false)]
    [InlineData("*67", "*67", false)]
    [InlineData("#31#5551234", "#31#5551234", false)]
    public void TryParse_NormalizesSeparatorsAndPlus(string text, string expected, bool global)
    {
        Assert.True(SipPhoneNumber.TryParse(text, out SipPhoneNumber? number));
        Assert.Equal(expected, number.ToString());
        Assert.Equal(global, number.IsGlobal);
    }

    // RFC 3966 section 6.
    [Fact]
    public void TryParse_Rfc3966Examples()
    {
        SipPhoneNumber us = SipPhoneNumber.Parse("tel:+1-201-555-0123");
        Assert.True(us.IsGlobal);
        Assert.Equal("12015550123", us.Digits);
        Assert.Equal("12015550123", us.E164Digits);

        SipPhoneNumber domain = SipPhoneNumber.Parse("tel:7042;phone-context=example.com");
        Assert.False(domain.IsGlobal);
        Assert.Equal("7042", domain.Digits);
        Assert.Equal("example.com", domain.PhoneContext);
        Assert.Null(domain.E164Digits);
        Assert.Equal("7042;phone-context=example.com", domain.ToString());

        SipPhoneNumber prefix = SipPhoneNumber.Parse("tel:863-1234;phone-context=+1-914-555");
        Assert.Equal("8631234", prefix.Digits);
        Assert.Equal("+1914555", prefix.PhoneContext);
        Assert.Equal("19145558631234", prefix.E164Digits);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("+")]
    [InlineData("alice")]
    [InlineData("bad")]
    [InlineData("anonymous")]
    [InlineData("+1555ABC")]
    [InlineData("+*67")]
    [InlineData("+1234567890123456")]
    [InlineData("555 123 4567@example.com")]
    [InlineData("tel:")]
    [InlineData("tel:+1 555")]
    [InlineData("1234;phone-context=")]
    [InlineData("1234;phone-context=-bad-.com")]
    [InlineData("1234;ext=abc")]
    [InlineData("1234;;ext=1")]
    [InlineData("1234;phone-context=a.com;phone-context=b.com")]
    public void TryParse_RefusesNonNumbers(string? text)
    {
        Assert.False(SipPhoneNumber.TryParse(text, out _));
    }

    [Fact]
    public void TryParse_AcceptsFifteenDigitE164AndParameters()
    {
        Assert.True(SipPhoneNumber.TryParse("+123456789012345", out _));
        SipPhoneNumber withExtension = SipPhoneNumber.Parse("+1-555-123-4567;ext=89");
        Assert.Equal("89", withExtension.Extension);
        Assert.Equal("+15551234567;ext=89", withExtension.ToString());
        Assert.Equal("+15551234567", SipPhoneNumber.Parse("+15551234567;isub=1411").ToString());
    }

    [Theory]
    [InlineData("sip:+15551234567@acme.pstn.twilio.com", "+15551234567")]
    [InlineData("sip:15551234567@sip.telnyx.com", "15551234567")]
    [InlineData("sips:+15551234567@sbc.bandwidth.com", "+15551234567")]
    [InlineData("sip:+1-212-555-1212:1234@gateway.com;user=phone", "+12125551212")]
    [InlineData("sip:+358-555-1234567;postd=pp22@foo.com;user=phone", "+3585551234567")]
    [InlineData("sip:+358-555-1234567;isub=1411;postd=pp22@foo.com;user=phone", "+3585551234567")]
    [InlineData("sip:863-1234;phone-context=+1-914-555@gw.example.com;user=phone", "8631234;phone-context=+1914555")]
    [InlineData("sip:1001@pbx.example.com", "1001")]
    [InlineData("tel:+1-201-555-0123", "+12015550123")]
    [InlineData("tel:7042;phone-context=example.com", "7042;phone-context=example.com")]
    [InlineData("tel:863-1234;phone-context=+1-914-555", "8631234;phone-context=+1914555")]
    [InlineData("tel:+1-201-555-0123;ext=12", "+12015550123;ext=12")]
    public void TryFromUri_ReadsTelAndUserPhone(string uri, string expected)
    {
        Assert.True(SipPhoneNumber.TryFromUri(SipUri.Parse(uri), out SipPhoneNumber? number));
        Assert.Equal(expected, number.ToString());
    }

    [Theory]
    [InlineData("sip:alice@example.com")]
    [InlineData("sip:anonymous@anonymous.invalid")]
    [InlineData("sip:example.com")]
    [InlineData("sip:bad@example.com")]
    [InlineData("mailto:alice@example.com")]
    public void TryFromUri_RefusesNames(string uri)
    {
        Assert.False(SipPhoneNumber.TryFromUri(SipUri.Parse(uri), out _));
        Assert.False(SipPhoneNumber.TryFromUri(null, out _));
    }

    [Fact]
    public void TryFromUri_HexLocalDigitsNeedUserPhone()
    {
        Assert.False(SipPhoneNumber.TryFromUri(SipUri.Parse("sip:ab12@pbx.example.com"), out _));
        Assert.True(SipPhoneNumber.TryFromUri(SipUri.Parse("sip:ab12;phone-context=example.com@pbx.example.com;user=phone"), out SipPhoneNumber? number));
        Assert.Equal("AB12", number.Digits);
    }

    // Design 4.4: +15551234567, 15551234567 and tel:+1-555-123-4567 match.
    [Theory]
    [InlineData("+15551234567", "15551234567")]
    [InlineData("+15551234567", "tel:+1-555-123-4567")]
    [InlineData("15551234567", "tel:+1-555-123-4567")]
    [InlineData("+1 (555) 123-4567", "+15551234567")]
    [InlineData("tel:863-1234;phone-context=+1-914-555", "+19145558631234")]
    [InlineData("tel:7042;phone-context=example.com", "tel:7042;phone-context=EXAMPLE.com.")]
    [InlineData("1001", "1001")]
    [InlineData("+15551234567;ext=1", "+15551234567;ext=2")]
    public void Matches_ComparesByDigits(string a, string b)
    {
        SipPhoneNumber x = SipPhoneNumber.Parse(a);
        SipPhoneNumber y = SipPhoneNumber.Parse(b);

        Assert.True(x.Matches(y));
        Assert.True(y.Matches(x));
    }

    [Theory]
    [InlineData("5551234567", "+15551234567")]
    [InlineData("5551234567", "15551234567")]
    [InlineData("+15551234567", "+15551234568")]
    [InlineData("tel:7042;phone-context=example.com", "7042")]
    [InlineData("tel:7042;phone-context=example.com", "tel:7042;phone-context=example.net")]
    [InlineData("tel:7042;phone-context=example.com", "+7042")]
    [InlineData("*67", "+67")]
    [InlineData("*67;phone-context=+1", "*67;phone-context=+44")]
    public void Matches_NationalNumbersNeedACountryCode(string a, string b)
    {
        SipPhoneNumber x = SipPhoneNumber.Parse(a);
        SipPhoneNumber y = SipPhoneNumber.Parse(b);

        Assert.False(x.Matches(y));
        Assert.False(y.Matches(x));
        Assert.False(x.Matches(null));
    }

    [Theory]
    [InlineData("5551234567", "+15551234567", "1", true)]
    [InlineData("5551234567", "15551234567", "1", true)]
    [InlineData("2079460958", "+442079460958", "44", true)]
    [InlineData("2079460958", "+12079460958", "44", false)]
    [InlineData("15551234567", "+15551234567", "1", true)]
    public void Matches_WithDefaultCountryCode(string a, string b, string countryCode, bool expected)
    {
        SipPhoneNumber x = SipPhoneNumber.Parse(a);
        SipPhoneNumber y = SipPhoneNumber.Parse(b);

        Assert.Equal(expected, x.Matches(y, countryCode));
        Assert.Equal(expected, y.Matches(x, countryCode));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("44")]
    [InlineData("358")]
    public void IsValidCountryCode_AcceptsOneToThreeDigits(string code)
    {
        Assert.True(SipPhoneNumber.IsValidCountryCode(code));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("+1")]
    [InlineData("1234")]
    [InlineData("4a")]
    public void IsValidCountryCode_RefusesOthers(string? code)
    {
        Assert.False(SipPhoneNumber.IsValidCountryCode(code));
        if (code is not null)
        {
            Assert.Throws<ArgumentException>(() => SipPhoneNumber.Parse("+15551234567").Matches(SipPhoneNumber.Parse("+15551234567"), code));
        }
    }

    // Design 16: Twilio and Bandwidth take E.164 with the plus; Telnyx sends and takes digits without it by default.
    [Theory]
    [InlineData("+1 555 123 4567", SipNumberFormat.E164WithPlus, null, "+15551234567")]
    [InlineData("+1 555 123 4567", SipNumberFormat.E164, null, "15551234567")]
    [InlineData("+1 555 123 4567", SipNumberFormat.AsDialed, null, "+15551234567")]
    [InlineData("15551234567", SipNumberFormat.E164WithPlus, null, "+15551234567")]
    [InlineData("15551234567", SipNumberFormat.E164, null, "15551234567")]
    [InlineData("(555) 123-4567", SipNumberFormat.E164WithPlus, "1", "+15551234567")]
    [InlineData("5551234567", SipNumberFormat.E164, "1", "15551234567")]
    [InlineData("5551234567", SipNumberFormat.AsDialed, "1", "5551234567")]
    [InlineData("tel:863-1234;phone-context=+1-914-555", SipNumberFormat.E164WithPlus, null, "+19145558631234")]
    [InlineData("1001", SipNumberFormat.AsDialed, null, "1001")]
    [InlineData("*67", SipNumberFormat.AsDialed, null, "*67")]
    public void Format_FollowsTheTrunkFormat(string text, SipNumberFormat format, string? countryCode, string expected)
    {
        Assert.Equal(expected, SipPhoneNumber.Parse(text).Format(format, countryCode));
    }

    [Theory]
    [InlineData("tel:7042;phone-context=example.com", SipNumberFormat.E164WithPlus, null)]
    [InlineData("*67", SipNumberFormat.E164, null)]
    [InlineData("123456789012345", SipNumberFormat.E164WithPlus, "44")]
    public void Format_RefusesNumbersWithoutAnE164Form(string text, SipNumberFormat format, string? countryCode)
    {
        SipPhoneNumber number = SipPhoneNumber.Parse(text);

        Assert.False(number.TryFormat(format, countryCode, out _));
        Assert.Throws<FormatException>(() => number.Format(format, countryCode));
        Assert.True(number.TryFormat(SipNumberFormat.AsDialed, countryCode, out _));
    }

    [Fact]
    public void Format_RefusesUndefinedFormats()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SipPhoneNumber.Parse("+15551234567").Format((SipNumberFormat)9));
    }

    [Fact]
    public void Equals_IsTheExactRfc3966Comparison()
    {
        Assert.Equal(SipPhoneNumber.Parse("tel:+1-201-555-0123"), SipPhoneNumber.Parse("+12015550123"));
        Assert.Equal(SipPhoneNumber.Parse("tel:+1-201-555-0123").GetHashCode(), SipPhoneNumber.Parse("+12015550123").GetHashCode());
        Assert.NotEqual(SipPhoneNumber.Parse("+12015550123"), SipPhoneNumber.Parse("12015550123"));
        Assert.Equal(SipPhoneNumber.Parse("tel:7042;phone-context=Example.COM"), SipPhoneNumber.Parse("7042;phone-context=example.com"));
    }
}
