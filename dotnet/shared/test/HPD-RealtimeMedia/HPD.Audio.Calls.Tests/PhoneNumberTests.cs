#nullable enable

using HPD.Audio.Calls;

namespace HPD.Audio.Calls.Tests;

public sealed class PhoneNumberTests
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
        Assert.True(PhoneNumber.TryParse(text, out PhoneNumber? number));
        Assert.Equal(expected, number.ToString());
        Assert.Equal(global, number.IsGlobal);
    }

    // RFC 3966 section 6.
    [Fact]
    public void TryParse_Rfc3966Examples()
    {
        PhoneNumber us = PhoneNumber.Parse("tel:+1-201-555-0123");
        Assert.True(us.IsGlobal);
        Assert.Equal("12015550123", us.Digits);
        Assert.Equal("12015550123", us.E164Digits);

        PhoneNumber domain = PhoneNumber.Parse("tel:7042;phone-context=example.com");
        Assert.False(domain.IsGlobal);
        Assert.Equal("7042", domain.Digits);
        Assert.Equal("example.com", domain.PhoneContext);
        Assert.Null(domain.E164Digits);
        Assert.Equal("7042;phone-context=example.com", domain.ToString());

        PhoneNumber prefix = PhoneNumber.Parse("tel:863-1234;phone-context=+1-914-555");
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
        Assert.False(PhoneNumber.TryParse(text, out _));
    }

    [Fact]
    public void TryParse_AcceptsFifteenDigitE164AndParameters()
    {
        Assert.True(PhoneNumber.TryParse("+123456789012345", out _));
        PhoneNumber withExtension = PhoneNumber.Parse("+1-555-123-4567;ext=89");
        Assert.Equal("89", withExtension.Extension);
        Assert.Equal("+15551234567;ext=89", withExtension.ToString());
        Assert.Equal("+15551234567", PhoneNumber.Parse("+15551234567;isub=1411").ToString());
    }

    // The user parts of the SIP URIs trunks send, decoded, and tel: subscribers (RFC 3966, RFC 3261 section 19.1.6).
    [Theory]
    [InlineData("+15551234567", false, "+15551234567")]
    [InlineData("15551234567", false, "15551234567")]
    [InlineData("+1-212-555-1212", true, "+12125551212")]
    [InlineData("+358-555-1234567;postd=pp22", true, "+3585551234567")]
    [InlineData("+358-555-1234567;isub=1411;postd=pp22", true, "+3585551234567")]
    [InlineData("863-1234;phone-context=+1-914-555", true, "8631234;phone-context=+1914555")]
    [InlineData("1001", false, "1001")]
    [InlineData("7042;phone-context=example.com", true, "7042;phone-context=example.com")]
    [InlineData("+1-201-555-0123;ext=12", true, "+12015550123;ext=12")]
    public void TryParseSubscriber_ReadsUserPartsAndTelSubscribers(string subscriber, bool hex, string expected)
    {
        Assert.True(PhoneNumber.TryParseSubscriber(subscriber, hex, out PhoneNumber? number));
        Assert.Equal(expected, number.ToString());
    }

    [Theory]
    [InlineData("alice")]
    [InlineData("anonymous")]
    [InlineData("bad")]
    [InlineData("+1 555 123")]
    [InlineData("")]
    public void TryParseSubscriber_RefusesNamesAndSpaces(string subscriber)
    {
        Assert.False(PhoneNumber.TryParseSubscriber(subscriber, allowHexDigits: false, out _));
    }

    [Fact]
    public void TryParseSubscriber_HexLocalDigitsNeedTheirFlag()
    {
        Assert.False(PhoneNumber.TryParseSubscriber("ab12", allowHexDigits: false, out _));
        Assert.True(PhoneNumber.TryParseSubscriber("ab12;phone-context=example.com", allowHexDigits: true, out PhoneNumber? number));
        Assert.Equal("AB12", number.Digits);
        Assert.Equal("AB12", PhoneNumber.Parse("tel:ab12;phone-context=example.com").Digits);
        Assert.False(PhoneNumber.TryParse("ab12", out _));
    }

    [Fact]
    public void TryParse_TelUriParameters_AreUnescaped()
    {
        Assert.Equal("7042;phone-context=example.com", PhoneNumber.Parse("tel:7042;phone-context=example%2Ecom").ToString());
        Assert.False(PhoneNumber.TryParse("tel:7042;phone-context=example%2", out _));
    }

    [Fact]
    public void TryWithParameters_ReplacesContextAndExtension()
    {
        Assert.True(PhoneNumber.Parse("8631234").TryWithParameters("+1-914-555", "12", out PhoneNumber? local));
        Assert.Equal("8631234;ext=12;phone-context=+1914555", local.ToString());
        Assert.True(PhoneNumber.Parse("+15551234567").TryWithParameters("example.com", null, out PhoneNumber? global));
        Assert.Null(global.PhoneContext);
        Assert.False(PhoneNumber.Parse("1234").TryWithParameters("-bad-", null, out _));
        Assert.False(PhoneNumber.Parse("1234").TryWithParameters(null, "x", out _));
    }

    // Numbers match by digits: +15551234567, 15551234567 and tel:+1-555-123-4567 match.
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
        PhoneNumber x = PhoneNumber.Parse(a);
        PhoneNumber y = PhoneNumber.Parse(b);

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
        PhoneNumber x = PhoneNumber.Parse(a);
        PhoneNumber y = PhoneNumber.Parse(b);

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
        PhoneNumber x = PhoneNumber.Parse(a);
        PhoneNumber y = PhoneNumber.Parse(b);

        Assert.Equal(expected, x.Matches(y, countryCode));
        Assert.Equal(expected, y.Matches(x, countryCode));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("44")]
    [InlineData("358")]
    public void IsValidCountryCode_AcceptsOneToThreeDigits(string code)
    {
        Assert.True(PhoneNumber.IsValidCountryCode(code));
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
        Assert.False(PhoneNumber.IsValidCountryCode(code));
        if (code is not null)
        {
            Assert.Throws<ArgumentException>(() => PhoneNumber.Parse("+15551234567").Matches(PhoneNumber.Parse("+15551234567"), code));
        }
    }

    [Theory]
    [InlineData("+1 555 123 4567", PhoneNumberFormat.E164WithPlus, null, "+15551234567")]
    [InlineData("+1 555 123 4567", PhoneNumberFormat.E164, null, "15551234567")]
    [InlineData("+1 555 123 4567", PhoneNumberFormat.AsDialed, null, "+15551234567")]
    [InlineData("15551234567", PhoneNumberFormat.E164WithPlus, null, "+15551234567")]
    [InlineData("15551234567", PhoneNumberFormat.E164, null, "15551234567")]
    [InlineData("(555) 123-4567", PhoneNumberFormat.E164WithPlus, "1", "+15551234567")]
    [InlineData("5551234567", PhoneNumberFormat.E164, "1", "15551234567")]
    [InlineData("5551234567", PhoneNumberFormat.AsDialed, "1", "5551234567")]
    [InlineData("tel:863-1234;phone-context=+1-914-555", PhoneNumberFormat.E164WithPlus, null, "+19145558631234")]
    [InlineData("1001", PhoneNumberFormat.AsDialed, null, "1001")]
    [InlineData("*67", PhoneNumberFormat.AsDialed, null, "*67")]
    public void Format_FollowsTheTrunkFormat(string text, PhoneNumberFormat format, string? countryCode, string expected)
    {
        Assert.Equal(expected, PhoneNumber.Parse(text).Format(format, countryCode));
    }

    [Theory]
    [InlineData("tel:7042;phone-context=example.com", PhoneNumberFormat.E164WithPlus, null)]
    [InlineData("*67", PhoneNumberFormat.E164, null)]
    [InlineData("123456789012345", PhoneNumberFormat.E164WithPlus, "44")]
    public void Format_RefusesNumbersWithoutAnE164Form(string text, PhoneNumberFormat format, string? countryCode)
    {
        PhoneNumber number = PhoneNumber.Parse(text);

        Assert.False(number.TryFormat(format, countryCode, out _));
        Assert.Throws<FormatException>(() => number.Format(format, countryCode));
        Assert.True(number.TryFormat(PhoneNumberFormat.AsDialed, countryCode, out _));
    }

    [Fact]
    public void Format_RefusesUndefinedFormats()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PhoneNumber.Parse("+15551234567").Format((PhoneNumberFormat)9));
    }

    [Fact]
    public void Equals_IsTheExactRfc3966Comparison()
    {
        Assert.Equal(PhoneNumber.Parse("tel:+1-201-555-0123"), PhoneNumber.Parse("+12015550123"));
        Assert.Equal(PhoneNumber.Parse("tel:+1-201-555-0123").GetHashCode(), PhoneNumber.Parse("+12015550123").GetHashCode());
        Assert.NotEqual(PhoneNumber.Parse("+12015550123"), PhoneNumber.Parse("12015550123"));
        Assert.Equal(PhoneNumber.Parse("tel:7042;phone-context=Example.COM"), PhoneNumber.Parse("7042;phone-context=example.com"));
    }
}
