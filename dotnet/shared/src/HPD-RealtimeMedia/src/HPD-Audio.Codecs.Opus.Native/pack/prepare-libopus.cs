#:property TargetFramework=net10.0
#:property PublishAot=false
#:property PackAsTool=false
#:property IsPackable=false
#:property GenerateDocumentationFile=false
#:property AllowUnsafeBlocks=true

// Builds libopus from the pinned upstream release for HPD-Audio.Codecs.Opus.Native.
//
//   dotnet run --file pack/prepare-libopus.cs -- --output-root obj/OpusPack [--rid <rid>]... [--cc <compiler>]
//
// The source tarball is verified against its published SHA-256, then compiled with the host's C
// compiler from Opus's own source lists, with the sources and defines of upstream's Makefile.unix
// (floating point, USE_ALLOCA) and -ffp-contract=off: clang fuses a*b+c into one rounding on arm64, where fused multiply-add is part of
// the base ISA, and gcc does on any target with FMA, so without the flag the encoder's float results, and with them the encoded
// bytes, would differ between platforms. Each library is loaded once to check it reports the pinned version.
// Results land in <output-root>/runtimes/<rid>/native, and libopus-manifest.json records every
// RID's digest. Run it on each platform (macOS builds both macOS RIDs); runs merge into the same
// manifest, and packing fails until every RID is present.

using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

const string OpusVersion = "1.5.2";
const string SourceUrl = "https://downloads.xiph.org/releases/opus/opus-1.5.2.tar.gz";
const string SourceSha256 = "65c1d2f78b9f2fb20082c38cbe47c951ad5839345876e46941612ee87f9a7ce1";

string outputRoot = Path.GetFullPath(Option("--output-root")
    ?? throw new ArgumentException("--output-root is required so MSBuild can pack the staged libraries."));
string[] rids = [.. args.Select((value, index) => (value, index)).Where(pair => pair.value == "--rid" && pair.index + 1 < args.Length).Select(pair => args[pair.index + 1])];
if (rids.Length == 0)
{
    rids = OperatingSystem.IsMacOS() ? ["osx-arm64", "osx-x64"] : [RuntimeInformation.RuntimeIdentifier];
}

string compiler = Option("--cc") ?? (OperatingSystem.IsWindows() ? "cl" : OperatingSystem.IsMacOS() ? "clang" : "cc");

string downloads = Path.Combine(outputRoot, "downloads");
string tarball = await DownloadAsync(SourceUrl, Path.Combine(downloads, $"opus-{OpusVersion}.tar.gz"), SourceSha256);
string source = Extract(tarball, Path.Combine(outputRoot, "source"));

string[] sources =
[
    .. MakeList(source, "silk_sources.mk", "SILK_SOURCES"),
    .. MakeList(source, "silk_sources.mk", "SILK_SOURCES_FLOAT"),
    .. MakeList(source, "celt_sources.mk", "CELT_SOURCES"),
    .. MakeList(source, "opus_sources.mk", "OPUS_SOURCES"),
    .. MakeList(source, "opus_sources.mk", "OPUS_SOURCES_FLOAT"),
];
string compilerVersion = await CompilerVersionAsync(compiler);
Console.WriteLine($"libopus {OpusVersion}: {sources.Length} sources, {compilerVersion}");

var built = new Dictionary<string, (string File, string Sha256)>();
foreach (string rid in rids)
{
    string library = await BuildAsync(rid);
    built[rid] = (Path.GetFileName(library), await Sha256Async(library));
    Console.WriteLine($"{rid}: {library} sha256:{built[rid].Sha256}");
}

File.Copy(Path.Combine(source, "COPYING"), Path.Combine(outputRoot, "opus-COPYING.txt"), overwrite: true);
await WriteManifestAsync();
return 0;

async Task<string> BuildAsync(string rid)
{
    string objects = Path.Combine(outputRoot, "build", rid);
    if (Directory.Exists(objects))
    {
        Directory.Delete(objects, recursive: true);
    }

    Directory.CreateDirectory(objects);
    bool msvc = Path.GetFileNameWithoutExtension(compiler).Equals("cl", StringComparison.OrdinalIgnoreCase);
    string[] target = TargetFlags(rid, msvc);
    string[] defines = ["OPUS_BUILD", "USE_ALLOCA", "HAVE_LRINT", "HAVE_LRINTF", $"PACKAGE_VERSION=\"{OpusVersion}\"", .. msvc ? new[] { "DLL_EXPORT" } : []];
    string[] includes = ["include", "silk", "celt", "silk/float"];

    var objectFiles = new string[sources.Length];
    await Parallel.ForEachAsync(Enumerable.Range(0, sources.Length), new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, async (index, _) =>
    {
        string input = Path.Combine(source, sources[index]);
        string output = Path.Combine(objects, sources[index].Replace('/', '_') + (msvc ? ".obj" : ".o"));
        objectFiles[index] = output;
        List<string> arguments = msvc
            ? ["/nologo", "/c", "/O2", "/MD", .. defines.Select(define => "/D" + define), .. includes.Select(include => "/I" + Path.Combine(source, include)), .. target, "/Fo" + output, input]
            : ["-c", "-O2", "-ffp-contract=off", "-fPIC", "-fvisibility=hidden", "-ffile-prefix-map=" + source + "=opus-" + OpusVersion,
               .. defines.Select(define => "-D" + define), .. includes.Select(include => "-I" + Path.Combine(source, include)), .. target, "-o", output, input];
        await RunAsync(compiler, arguments);
    });

    string nativeDirectory = Path.Combine(outputRoot, "runtimes", rid, "native");
    Directory.CreateDirectory(nativeDirectory);
    string fileName = rid.StartsWith("osx", StringComparison.Ordinal) ? "libopus.dylib" : rid.StartsWith("win", StringComparison.Ordinal) ? "opus.dll" : "libopus.so";
    string library = Path.Combine(nativeDirectory, fileName);
    List<string> link = rid switch
    {
        _ when msvc => ["/nologo", "/LD", "/MD", .. objectFiles, "/Fe" + library, "/link", "/OPT:REF"],
        _ when rid.StartsWith("osx", StringComparison.Ordinal) => ["-dynamiclib", .. target, "-install_name", "@rpath/libopus.dylib", "-Wl,-dead_strip", "-o", library, .. objectFiles, "-lm"],
        _ => ["-shared", .. target, "-Wl,-soname,libopus.so.0", "-Wl,--as-needed", "-Wl,--gc-sections", "-o", library, .. objectFiles, "-lm"],
    };
    await RunAsync(compiler, link);
    Verify(rid, library);
    return library;
}

static string[] TargetFlags(string rid, bool msvc) => rid switch
{
    "osx-arm64" => ["-arch", "arm64", "-mmacosx-version-min=11.0"],
    "osx-x64" => ["-arch", "x86_64", "-mmacosx-version-min=10.15"],
    "linux-x64" or "linux-arm64" or "linux-musl-x64" or "linux-musl-arm64" => [],
    "win-x64" or "win-arm64" when msvc => [],
    _ => throw new ArgumentException($"Unsupported RID '{rid}'. Build each RID on its own platform, or pass --cc with a cross compiler."),
};

// Loads a library built for this machine and checks it is the pinned libopus.
static void Verify(string rid, string library)
{
    if (rid != RuntimeInformation.RuntimeIdentifier)
    {
        Console.WriteLine($"{rid}: not loadable on {RuntimeInformation.RuntimeIdentifier}; checked by the platform that runs it.");
        return;
    }

    IntPtr handle = NativeLibrary.Load(library);
    try
    {
        unsafe
        {
            var version = (delegate* unmanaged[Cdecl]<IntPtr>)NativeLibrary.GetExport(handle, "opus_get_version_string");
            string reported = Marshal.PtrToStringUTF8(version()) ?? string.Empty;
            if (reported != $"libopus {OpusVersion}")
            {
                throw new InvalidOperationException($"{library} reports '{reported}', expected 'libopus {OpusVersion}'.");
            }
        }

        foreach (string export in new[] { "opus_encoder_create", "opus_encode", "opus_encoder_ctl", "opus_decoder_create", "opus_decode" })
        {
            _ = NativeLibrary.GetExport(handle, export);
        }
    }
    finally
    {
        NativeLibrary.Free(handle);
    }
}

async Task WriteManifestAsync()
{
    string path = Path.Combine(outputRoot, "libopus-manifest.json");
    JsonObject manifest = File.Exists(path) ? JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject() : new JsonObject();
    if ((string?)manifest["version"] is { } existing && existing != OpusVersion)
    {
        throw new InvalidOperationException($"{path} is for libopus {existing}; delete it to stage {OpusVersion}.");
    }

    manifest["version"] = OpusVersion;
    manifest["source"] = SourceUrl;
    manifest["sourceSha256"] = SourceSha256;
    manifest["configuration"] = "Makefile.unix sources and defines: floating point, USE_ALLOCA, HAVE_LRINT(F); -O2; -ffp-contract=off (no fused multiply-add, so arm64 and x64 round alike); no SIMD runtime dispatch";
    JsonObject runtimes = manifest["runtimes"] as JsonObject ?? new JsonObject();
    foreach ((string rid, (string file, string sha256)) in built)
    {
        runtimes[rid] = new JsonObject { ["file"] = $"runtimes/{rid}/native/{file}", ["sha256"] = sha256, ["compiler"] = compilerVersion };
    }

    manifest["runtimes"] = new JsonObject(runtimes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
    await File.WriteAllTextAsync(path, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    Console.WriteLine(path);
}

static string[] MakeList(string root, string file, string variable)
{
    string[] lines = File.ReadAllLines(Path.Combine(root, file));
    var values = new List<string>();
    bool inside = false;
    foreach (string raw in lines)
    {
        string line = raw.Trim();
        if (!inside)
        {
            if (!line.StartsWith(variable + " =", StringComparison.Ordinal))
            {
                continue;
            }

            inside = true;
            line = line[(variable.Length + 2)..].Trim();
        }

        bool continues = line.EndsWith('\\');
        values.AddRange(line.TrimEnd('\\').Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (!continues)
        {
            break;
        }
    }

    return values.Count > 0 ? [.. values] : throw new InvalidDataException($"{file} has no {variable}.");
}

static async Task<string> DownloadAsync(string url, string destination, string expectedSha256)
{
    if (!File.Exists(destination) || await Sha256Async(destination) != expectedSha256)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await File.WriteAllBytesAsync(destination, await FetchAsync(url));
    }

    string digest = await Sha256Async(destination);
    return digest == expectedSha256 ? destination : throw new InvalidOperationException($"SHA-256 mismatch for '{url}': {digest}.");
}

// Three tries for a transport error: a connection that failed or dropped, or a timeout. An HTTP status is an answer and is
// not retried, and the caller checks the digest of what arrived.
static async Task<byte[]> FetchAsync(string url)
{
    using var http = new HttpClient();
    http.DefaultRequestHeaders.UserAgent.ParseAdd("HPD-RealtimeMedia-OpusPack/1.0");
    for (int attempt = 1; ; attempt++)
    {
        try
        {
            return await http.GetByteArrayAsync(url);
        }
        catch (Exception ex) when (attempt < 3 && ex is HttpRequestException { StatusCode: null } or IOException or TaskCanceledException)
        {
            Console.Error.WriteLine($"Downloading '{url}' failed (try {attempt} of 3): {ex.Message}");
            await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
        }
    }
}

static string Extract(string archive, string destination)
{
    if (Directory.Exists(destination))
    {
        Directory.Delete(destination, recursive: true);
    }

    Directory.CreateDirectory(destination);
    using FileStream file = File.OpenRead(archive);
    using var gzip = new GZipStream(file, CompressionMode.Decompress);
    TarFile.ExtractToDirectory(gzip, destination, overwriteFiles: true);
    return Path.Combine(destination, $"opus-{OpusVersion}");
}

static async Task<string> Sha256Async(string path)
{
    await using FileStream stream = File.OpenRead(path);
    return Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
}

static async Task<string> CompilerVersionAsync(string compiler)
{
    bool msvc = Path.GetFileNameWithoutExtension(compiler).Equals("cl", StringComparison.OrdinalIgnoreCase);
    (string stdout, string stderr) = await RunAsync(compiler, msvc ? [] : ["--version"], allowFailure: msvc);
    string text = msvc ? stderr : stdout;
    return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? compiler;
}

static async Task<(string StandardOutput, string StandardError)> RunAsync(string fileName, IEnumerable<string> arguments, bool allowFailure = false)
{
    var start = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (string argument in arguments)
    {
        start.ArgumentList.Add(argument);
    }

    using Process process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{fileName}'.");
    Task<string> stdout = process.StandardOutput.ReadToEndAsync();
    Task<string> stderr = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    if (process.ExitCode != 0 && !allowFailure)
    {
        throw new InvalidOperationException($"'{fileName} {string.Join(' ', start.ArgumentList)}' failed ({process.ExitCode}):\n{await stderr}{await stdout}");
    }

    return (await stdout, await stderr);
}

string? Option(string name) => args.SkipWhile(argument => argument != name).Skip(1).FirstOrDefault();
