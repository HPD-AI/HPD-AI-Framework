namespace HPD.Environment.Sandboxing.Network;

/// <summary>What tells programs where the filter for internet access is.</summary>
internal static class ProxyVariables
{
    /// <summary>The names in both spellings, because programs differ in which they read.</summary>
    public static IEnumerable<(string Name, string Value)> At(int httpPort)
    {
        string proxy = $"http://127.0.0.1:{httpPort}";
        const string direct = "localhost,127.0.0.1,::1,*.local,.local";
        return
        [
            ("HTTP_PROXY", proxy), ("HTTPS_PROXY", proxy), ("http_proxy", proxy), ("https_proxy", proxy),
            ("NO_PROXY", direct), ("no_proxy", direct),
        ];
    }
}
