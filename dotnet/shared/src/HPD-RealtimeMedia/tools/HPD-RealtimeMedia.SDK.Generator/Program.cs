// hpd-realtime-media-sdk --target <language> --input <openapi.json> --output <directory> [--package <name>]
//
// One CLI for every client language, each a generator over the same IR (sdk-ir.json). TypeScript
// is implemented; Python, Go, and C# are planned slots that will consume the same IR and the same
// conformance fixtures.
using System.Text.Json;
using HPD.RealtimeMedia.Sdk.TypeScript;

string? target = null;
string? input = null;
string? output = null;
string? package = null;
for (int i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--target": target = args[++i]; break;
        case "--input": input = args[++i]; break;
        case "--output": output = args[++i]; break;
        case "--package": package = args[++i]; break;
    }
}

const string Usage = "Usage: hpd-realtime-media-sdk --target typescript --input <openapi.json> --output <directory> [--package <name>]";
if (target is null || input is null || output is null)
{
    Console.Error.WriteLine(Usage);
    return 1;
}

try
{
    object manifest = target switch
    {
        "typescript" => await new TypeScriptSdkGenerator().GenerateAsync(new TypeScriptGeneratorOptions(input, output, package ?? "@hpd/realtime-media-client")),
        "python" or "go" or "csharp" => throw new NotSupportedException($"The {target} client is planned; it will be generated from the same IR (sdk-ir.json)."),
        _ => throw new ArgumentException($"Unknown target '{target}'.")
    };
    Console.WriteLine(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    return 0;
}
catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or ArgumentException or IOException)
{
    Console.Error.WriteLine(exception.Message);
    Console.Error.WriteLine(Usage);
    return 1;
}
