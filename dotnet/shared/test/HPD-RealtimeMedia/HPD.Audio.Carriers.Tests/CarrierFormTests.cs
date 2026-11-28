#nullable enable

using System.Text;

namespace HPD.Audio.Carriers.Tests;

public sealed class CarrierFormTests
{
    [Fact]
    public void Form_DecodesPlusAndPercent_KeepingOrder()
    {
        Assert.True(CarrierForm.TryParse("To=%2B18005551212&From=+14158675309&Caller=a+b%20c&Empty=&Flag"u8, out var fields));

        Assert.Equal(
            [new("To", "+18005551212"), new("From", " 14158675309"), new("Caller", "a b c"), new("Empty", ""), new("Flag", "")],
            fields);
    }

    [Fact]
    public void Form_DecodesUtf8_AndSkipsEmptySegments()
    {
        Assert.True(CarrierForm.TryParse("&name=J%C3%BCrgen&&city=K%C3%B6ln&"u8, out var fields));

        Assert.Equal([new("name", "Jürgen"), new("city", "Köln")], fields);
    }

    [Theory]
    [InlineData("a=1&a=2")]
    [InlineData("a=1&b=2&a=1")]
    [InlineData("a=%2")]
    [InlineData("a=%zz")]
    [InlineData("%=1")]
    public void Form_RejectsRepeatedKeysAndMalformedEscapes(string body)
    {
        Assert.False(CarrierForm.TryParse(Encoding.UTF8.GetBytes(body), out var fields));
        Assert.Empty(fields);
    }

    [Fact]
    public void Form_RejectsInvalidUtf8()
    {
        Assert.False(CarrierForm.TryParse([(byte)'a', (byte)'=', 0xFF, 0xFE], out _));
    }

    [Fact]
    public void Request_ParsesTheFormOnlyForFormContent_AndTheQueryFromTheUrl()
    {
        var form = new CarrierHttpRequest
        {
            Url = "https://example.com/phone/fake?agent=sales&lang=en#ignored",
            Method = "POST",
            Headers = new Dictionary<string, string>(),
            ContentType = "application/x-www-form-urlencoded; charset=utf-8",
            Body = "CallId=CA1"u8.ToArray()
        };
        var json = new CarrierHttpRequest
        {
            Url = "https://example.com/phone/fake?a=1&a=2",
            Method = "POST",
            Headers = new Dictionary<string, string>(),
            ContentType = "application/json",
            Body = "CallId=CA1"u8.ToArray()
        };

        Assert.Equal([new("CallId", "CA1")], form.Form!);
        Assert.Equal([new("agent", "sales"), new("lang", "en")], form.Query!);
        Assert.Null(json.Form);
        Assert.Null(json.Query);
    }

    [Theory]
    [InlineData("http://localhost:5211/phone/fake?x=1", "https://public.example", "https://public.example/phone/fake?x=1")]
    [InlineData("http://localhost:5211/base/phone/fake", "https://public.example/", "https://public.example/base/phone/fake")]
    [InlineData("http://localhost:5211?x=1", "https://public.example", "https://public.example/?x=1")]
    [InlineData("http://localhost:5211/phone", null, "http://localhost:5211/phone")]
    public void Url_ReplacesSchemeAndHostWithThePublicBase(string received, string? publicBase, string expected)
    {
        Assert.Equal(expected, CarrierUrl.ToPublic(received, publicBase));
    }
}
