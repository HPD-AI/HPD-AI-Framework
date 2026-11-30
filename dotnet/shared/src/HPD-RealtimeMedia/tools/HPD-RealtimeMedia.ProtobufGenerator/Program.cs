// hpd-protobuf-generator --contracts <dir> --output <dir> --test-output <dir> [--check]
//
// Reads messages.txt and the .proto files in --contracts, emits the C# codec for the transitive
// closure of the listed messages into --output and the test-only JSON writer into --test-output.
// --check writes nothing and exits with 1 when the checked-in files are stale.
//
// From dotnet/shared/src/HPD-RealtimeMedia:
//   dotnet run --project tools/HPD-RealtimeMedia.ProtobufGenerator -- --contracts contracts/livekit
//     --output src/HPD-Media.LiveKit/Protocol/Generated
//     --test-output ../../test/HPD-RealtimeMedia/HPD.Media.LiveKit.Tests/Generated
using HPD.RealtimeMedia.ProtobufGenerator;

const string Usage = "Usage: hpd-protobuf-generator --contracts <dir> --output <dir> --test-output <dir> [--check]";
string? contracts = null;
string? output = null;
string? testOutput = null;
bool check = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--contracts" when i + 1 < args.Length: contracts = args[++i]; break;
        case "--output" when i + 1 < args.Length: output = args[++i]; break;
        case "--test-output" when i + 1 < args.Length: testOutput = args[++i]; break;
        case "--check": check = true; break;
        default:
            Console.Error.WriteLine($"Unknown argument '{args[i]}'.");
            Console.Error.WriteLine(Usage);
            return 2;
    }
}

if (contracts is null || output is null || testOutput is null)
{
    Console.Error.WriteLine(Usage);
    return 2;
}

try
{
    GeneratorResult result = ProtoCodeGenerator.GenerateFromDirectory(contracts);
    IReadOnlyList<string> changed = [
        .. ProtoCodeGenerator.Write(result.RuntimeFiles, output, check),
        .. ProtoCodeGenerator.Write(result.TestFiles, testOutput, check),
    ];
    int messages = result.Model.Messages.Count();
    int enums = result.Model.Enums.Count();
    Console.WriteLine($"{messages} messages, {enums} enums, {result.Model.Omitted.Count} omitted fields.");
    foreach (string name in changed)
    {
        Console.WriteLine((check ? "stale: " : "written: ") + name);
    }

    return check && changed.Count > 0 ? 1 : 0;
}
catch (Exception exception) when (exception is ProtoParseException or IOException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
