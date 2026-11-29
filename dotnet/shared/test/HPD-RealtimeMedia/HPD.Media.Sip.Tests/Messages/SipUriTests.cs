namespace HPD.Media.Sip.Tests.Messages;

public sealed class SipUriTests
{
    // RFC 3261 section 19.1.4, the equivalent sets.
    [Theory]
    [InlineData("sip:%61lice@atlanta.com;transport=TCP", "sip:alice@AtLanTa.CoM;Transport=tcp")]
    [InlineData("sip:carol@chicago.com", "sip:carol@chicago.com;newparam=5")]
    [InlineData("sip:carol@chicago.com", "sip:carol@chicago.com;security=on")]
    [InlineData("sip:carol@chicago.com;newparam=5", "sip:carol@chicago.com;security=on")]
    [InlineData("sip:biloxi.com;transport=tcp;method=REGISTER?to=sip:bob%40biloxi.com", "sip:biloxi.com;method=REGISTER;transport=tcp?to=sip:bob%40biloxi.com")]
    [InlineData("sip:alice@atlanta.com?subject=project%20x&priority=urgent", "sip:alice@atlanta.com?priority=urgent&subject=project%20x")]
    public void Rfc3261EquivalentUris(string a, string b)
    {
        SipUri x = SipUri.Parse(a);
        SipUri y = SipUri.Parse(b);
        Assert.Equal(x, y);
        Assert.Equal(y, x);
        Assert.Equal(x.GetHashCode(), y.GetHashCode());
    }

    // RFC 3261 section 19.1.4, the non-equivalent sets.
    [Theory]
    [InlineData("SIP:ALICE@AtLanTa.CoM;Transport=udp", "sip:alice@AtLanTa.CoM;Transport=UDP")]
    [InlineData("sip:bob@biloxi.com", "sip:bob@biloxi.com:5060")]
    [InlineData("sip:bob@biloxi.com", "sip:bob@biloxi.com;transport=udp")]
    [InlineData("sip:bob@biloxi.com", "sip:bob@biloxi.com:6000;transport=tcp")]
    [InlineData("sip:carol@chicago.com", "sip:carol@chicago.com?Subject=next%20meeting")]
    [InlineData("sip:bob@phone21.boxesbybob.com", "sip:bob@192.0.2.4")]
    [InlineData("sip:carol@chicago.com;security=on", "sip:carol@chicago.com;security=off")]
    [InlineData("sip:alice@atlanta.com", "sips:alice@atlanta.com")]
    [InlineData("sip:atlanta.com", "sip:alice@atlanta.com")]
    [InlineData("sip:alice@atlanta.com", "sip:alice:secret@atlanta.com")]
    [InlineData("sip:alice@atlanta.com", "sip:alice@atlanta.com;maddr=192.0.2.1")]
    [InlineData("sip:alice@atlanta.com", "sip:alice@atlanta.com;user=phone")]
    [InlineData("sip:alice@atlanta.com", "sip:alice@atlanta.com;ttl=1")]
    [InlineData("sip:alice@atlanta.com", "sip:alice@atlanta.com;method=INVITE")]
    [InlineData("sip:a%3Bb@atlanta.com", "sip:a;b@atlanta.com")]
    public void Rfc3261NonEquivalentUris(string a, string b)
    {
        Assert.NotEqual(SipUri.Parse(a), SipUri.Parse(b));
        Assert.NotEqual(SipUri.Parse(b), SipUri.Parse(a));
    }

    [Fact]
    public void EscapeCaseDoesNotMatterForReservedEscapes()
    {
        Assert.Equal(SipUri.Parse("sip:a%3bb@h"), SipUri.Parse("sip:a%3Bb@h"));
    }

    [Fact]
    public void Ipv6HostsCompareByAddress()
    {
        Assert.Equal(SipUri.Parse("sip:[2001:db8::1]"), SipUri.Parse("sip:[2001:DB8:0:0::1]"));
        Assert.NotEqual(SipUri.Parse("sip:[2001:db8::1]"), SipUri.Parse("sip:[2001:db8::2]"));
        Assert.NotEqual(SipUri.Parse("sip:[::ffff:192.0.2.1]"), SipUri.Parse("sip:192.0.2.1"));
    }

    [Fact]
    public void ParsesComponents()
    {
        SipUri uri = SipUri.Parse("sips:alice:pass%20word@[2001:db8::7]:5061;transport=tls;lr;maddr=10.0.0.1?Subject=hi%20there&Priority=urgent");
        Assert.Equal(SipUriScheme.Sips, uri.Scheme);
        Assert.True(uri.IsSecure);
        Assert.Equal("alice", uri.User);
        Assert.Equal("pass word", uri.Password);
        Assert.Equal("2001:db8::7", uri.Host);
        Assert.Equal(SipHostKind.IPv6, uri.HostKind);
        Assert.Equal(5061, uri.Port);
        Assert.Equal("tls", uri.Transport);
        Assert.True(uri.LooseRouting);
        Assert.Equal("10.0.0.1", uri.MaddrParameter);
        Assert.Equal("hi there", uri.Headers["Subject"]);
        Assert.Equal("urgent", uri.Headers["priority"]);
    }

    [Fact]
    public void KeepsTheOriginalTextOfParsedUris()
    {
        const string text = "sip:%75se%72@Example.COM;Transport=TCP;lr";
        Assert.Equal(text, SipUri.Parse(text).ToString());
    }

    [Fact]
    public void BuildsCanonicalEscapedForm()
    {
        SipUri uri = SipUri.Create(SipUriScheme.Sip, "alice smith@corp", "example.com", 5060, new SipParameters([new SipParameter("transport", "tcp"), new SipParameter("lr", null)]));
        Assert.Equal("sip:alice%20smith%40corp@example.com:5060;transport=tcp;lr", uri.ToString());
        Assert.Equal(uri, SipUri.Parse(uri.ToString()));
        Assert.Equal("sip:[2001:db8::1]:5070", SipUri.Create(SipUriScheme.Sip, null, "[2001:db8::1]", 5070).ToString());
        Assert.Equal("sip:[2001:db8::1]", SipUri.Create(SipUriScheme.Sip, null, "2001:db8::1").ToString());
    }

    [Fact]
    public void WithMethodsReturnModifiedCopies()
    {
        SipUri uri = SipUri.Parse("sip:bob@biloxi.com;transport=udp");
        Assert.Equal("sip:bob@biloxi.com;transport=tcp", uri.WithParameter("transport", "tcp").ToString());
        Assert.Equal("sip:bob@biloxi.com", uri.WithoutParameter("transport").ToString());
        Assert.Equal("sip:carol@biloxi.com;transport=udp", uri.WithUser("carol").ToString());
        Assert.Equal("sip:biloxi.com;transport=udp", uri.WithUser(null).ToString());
        Assert.Equal("sip:bob@192.0.2.1:5070;transport=udp", uri.WithHostPort("192.0.2.1", 5070).ToString());
        Assert.Equal("sips:bob@biloxi.com;transport=udp", uri.WithScheme(SipUriScheme.Sips).ToString());
        Assert.Equal("sip:bob@biloxi.com;transport=udp?Replaces=a%40b%3Bto-tag%3Dx", uri.WithHeaders(new SipParameters([new SipParameter("Replaces", "a@b;to-tag=x")])).ToString());
        Assert.Equal("sip:bob@biloxi.com;transport=udp", uri.ToString());
    }

    [Fact]
    public void UserPartEndsAtTheFirstAtSignAndToleratesAtInParameters()
    {
        SipUri uri = SipUri.Parse("sip:alice@host.example.com;p=x@y?Replaces=call@host%3Bto-tag%3D1");
        Assert.Equal("alice", uri.User);
        Assert.Equal("host.example.com", uri.Host);
        Assert.Equal("x@y", uri.Parameters["p"]);
        Assert.Equal("call@host;to-tag=1", uri.Headers["Replaces"]);
        Assert.Null(SipUri.Parse("sip:host.example.com;maddr=10.0.0.1").User);
        Assert.Equal("user;par=u@example.net", SipUri.Parse("sip:user;par=u%40example.net@example.com").User);
    }

    [Fact]
    public void ToleratesHashInUserAndUnderscoreInHost()
    {
        SipUri uri = SipUri.Parse("sip:*67#5551234@my_pbx.local");
        Assert.Equal("*67#5551234", uri.User);
        Assert.Equal("my_pbx.local", uri.Host);
        Assert.Equal("sip:*67#5551234@my_pbx.local", uri.ToString());
        Assert.Equal("sip:*67#5551234@my_pbx.local:5060", uri.WithHostPort("my_pbx.local", 5060).ToString());
        Assert.Equal("sip:*67%231@my_pbx.local", uri.WithUser("*67#1").ToString());
    }

    [Theory]
    [InlineData("tel:+1-201-555-0123", "+1-201-555-0123", true)]
    [InlineData("tel:7042;phone-context=example.com", "7042", true)]
    [InlineData("tel:863-1234;phone-context=+1-914-555", "863-1234", true)]
    [InlineData("tel:*69", "*69", true)]
    [InlineData("tel:+", "", false)]
    [InlineData("tel:+1-abc", "", false)]
    [InlineData("tel:", "", false)]
    public void TelUris(string text, string number, bool valid)
    {
        Assert.Equal(valid, SipUri.TryParse(text, out SipUri? uri));
        if (valid)
        {
            Assert.Equal(SipUriScheme.Tel, uri!.Scheme);
            Assert.Equal(number, uri.Opaque);
            Assert.Equal(SipHostKind.None, uri.HostKind);
            Assert.Equal(text, uri.ToString());
        }
    }

    [Fact]
    public void TelComparisonIgnoresVisualSeparatorsAndParameterOrder()
    {
        Assert.Equal(SipUri.Parse("tel:+1-201-555-0123"), SipUri.Parse("tel:+12015550123"));
        Assert.Equal(SipUri.Parse("tel:7042;phone-context=example.com;ext=1"), SipUri.Parse("tel:7042;ext=1;phone-context=EXAMPLE.com"));
        Assert.NotEqual(SipUri.Parse("tel:7042;phone-context=example.com"), SipUri.Parse("tel:7042;phone-context=example.net"));
        Assert.NotEqual(SipUri.Parse("tel:+12015550123"), SipUri.Parse("sip:+12015550123@example.com"));
        Assert.Equal("phone-context", SipUri.CreateTel("7042", new SipParameters([new SipParameter("phone-context", "example.com")])).Parameters[0].Name);
    }

    [Theory]
    [InlineData("urn:service:sos", "urn", "service:sos")]
    [InlineData("http://www.example.com/a?b=c", "http", "//www.example.com/a?b=c")]
    [InlineData("mailto:alice@example.com", "mailto", "alice@example.com")]
    public void OtherSchemesKeepTheirOpaqueText(string text, string scheme, string opaque)
    {
        SipUri uri = SipUri.Parse(text);
        Assert.Equal(SipUriScheme.Other, uri.Scheme);
        Assert.Equal(scheme, uri.SchemeName);
        Assert.Equal(opaque, uri.Opaque);
        Assert.Equal(SipUri.Parse(text), uri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sip:")]
    [InlineData("sip:@host")]
    [InlineData("sip:user@")]
    [InlineData("sip:host:99999")]
    [InlineData("sip:host:12a")]
    [InlineData("sip:host:")]
    [InlineData("sip:[::1")]
    [InlineData("sip:[zz::1]")]
    [InlineData("sip:user@host;")]
    [InlineData("sip:user@host;=x")]
    [InlineData("sip:user@host;p=")]
    [InlineData("sip:host?")]
    [InlineData("sip:host?a")]
    [InlineData(" sip:host")]
    [InlineData("sip:ho st")]
    [InlineData("<sip:host>")]
    [InlineData("sip:us%2er@host%zz")]
    [InlineData("sip:us%2@host")]
    [InlineData("sip:2001:db8::10")]
    [InlineData("sip:-host")]
    [InlineData("1sip:host")]
    [InlineData("sip:a:b:c@host")]
    [InlineData("other:with space")]
    public void RejectsMalformedUris(string text)
    {
        Assert.False(SipUri.TryParse(text, out _));
    }

    [Fact]
    public void ParameterLimitIsEnforced()
    {
        string many = "sip:host" + string.Concat(Enumerable.Range(0, 101).Select(i => ";p" + i));
        Assert.False(SipUri.TryParse(many, out _));
        Assert.True(SipUri.TryParse("sip:host" + string.Concat(Enumerable.Range(0, 100).Select(i => ";p" + i)), out _));
    }

    [Fact]
    public void Ipv4HostsAreClassified()
    {
        Assert.Equal(SipHostKind.IPv4, SipUri.Parse("sip:192.0.2.1:5060").HostKind);
        Assert.Equal(SipHostKind.Domain, SipUri.Parse("sip:example.com").HostKind);
        Assert.Equal(SipHostKind.Domain, SipUri.Parse("sip:1.2.3.999").HostKind);
        Assert.Equal(SipUri.Parse("sip:192.0.2.1"), SipUri.Parse("sip:192.000.002.001"));
    }

    [Fact]
    public void CreateRejectsInvalidInput()
    {
        Assert.Throws<ArgumentException>(() => SipUri.Create(SipUriScheme.Tel, null, "example.com"));
        Assert.Throws<ArgumentException>(() => SipUri.Create(SipUriScheme.Sip, null, "bad host"));
        Assert.Throws<ArgumentException>(() => SipUri.Create(SipUriScheme.Sip, string.Empty, "example.com"));
        Assert.Throws<ArgumentOutOfRangeException>(() => SipUri.Create(SipUriScheme.Sip, null, "example.com", 70000));
        Assert.Throws<ArgumentException>(() => SipUri.CreateTel("+abc"));
        Assert.Throws<InvalidOperationException>(() => SipUri.Parse("tel:+1").WithUser("x"));
    }

    [Fact]
    public void UnspecifiedAddressesAreRecognized()
    {
        Assert.True(SipHost.IsUnspecified("0.0.0.0"));
        Assert.True(SipHost.IsUnspecified("::"));
        Assert.True(SipHost.IsUnspecified("[::]"));
        Assert.True(SipHost.IsUnspecified("0:0:0:0:0:0:0:0"));
        Assert.True(SipHost.IsUnspecified("::ffff:0.0.0.0"));
        Assert.True(SipHost.IsUnspecified("[::ffff:0:0]"));
        Assert.False(SipHost.IsUnspecified("::1"));
        Assert.False(SipHost.IsUnspecified("::ffff:192.0.2.1"));
        Assert.False(SipHost.IsUnspecified("0.0.0.1"));
        Assert.False(SipHost.IsUnspecified("example.com"));
    }

    [Theory]
    [InlineData("::", true)]
    [InlineData("::1", true)]
    [InlineData("1::", true)]
    [InlineData("2001:db8::9:1", true)]
    [InlineData("2001:db8:0:0:0:0:0:1", true)]
    [InlineData("::ffff:192.0.2.1", true)]
    [InlineData("2001:db8:::192.0.2.1", true)]
    [InlineData("2001:db8:0:0:0:0:0:0:1", false)]
    [InlineData("2001::db8::1", false)]
    [InlineData("12345::1", false)]
    [InlineData(":1", false)]
    [InlineData("1:", false)]
    [InlineData("1:2:3:4:5:6:7", false)]
    [InlineData("::ffff:192.0.2.256", false)]
    [InlineData("g::1", false)]
    public void Ipv6Validation(string text, bool valid)
    {
        Assert.Equal(valid, SipHost.IsValidIPv6(text));
    }
}
