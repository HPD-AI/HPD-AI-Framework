using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using HPD.Agent;
using HPD.Agent.Serialization;
using HPD.Agent.ToolHarness.Coding.Debugging;
using HPD.Environment.Contracts;
using HPDOS.ToolHarnesses.Middleware;

/// <summary>
/// Shared partial class for coding toolharness functions.
/// </summary>
[ToolHarnessAgentResource(typeof(CodingDebugResource))]
[UsesEnvironment(EnvironmentFeatureIds.Files, Optional = [EnvironmentFeatureIds.Commands])]
[Collapse(
    "Contains tools for coding operations: file operations, code search, shell execution, and code analysis.",
    SystemPrompt = CodingToolHarnessPrompts.SystemPrompt,
    Middlewares = [
        typeof(EnvironmentContextMiddleware),
        typeof(CodingLanguageServerMiddleware)
    ])]
public partial class CodingToolHarness
{

    private readonly IConfig<CodingHarnessConfig> _config;
    static CodingToolHarness()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        HpdAgentJsonUtilities.RegisterTypeInfoResolver(CodingToolHarnessJsonContext.Default);
    }

    /// <summary>Creates a coding harness with its bound settings.</summary>
    public CodingToolHarness(
        IConfig<CodingHarnessConfig> config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    private static StringComparer GetPathComparer()
        => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string NormalizePatternSeparators(string pattern)
        => pattern.Replace('\\', '/');

    private static string BuildMissingDirectoryMessage(string fullPath)
        => "Directory does not exist.";

    private static XmlWriter CreateCodingToolHarnessXmlWriter(StringBuilder builder)
    {
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            Indent = false,
            NewLineHandling = NewLineHandling.None
        };

        return XmlWriter.Create(builder, settings);
    }

    private static string FormatBool(bool value)
        => value.ToString().ToLowerInvariant();

    private static string FormatEnum<TEnum>(TEnum value)
        where TEnum : struct, Enum
        => string.Concat(value.ToString().Select((ch, index) =>
            index > 0 && char.IsUpper(ch) ? "_" + char.ToLowerInvariant(ch) : char.ToLowerInvariant(ch).ToString()));
}
