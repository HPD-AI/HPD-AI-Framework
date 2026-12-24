#:property TargetFramework=net10.0
#:property PublishAot=false
#:property PackAsTool=false
#:property IsPackable=false
#:property GenerateDocumentationFile=false
#:property AllowUnsafeBlocks=true

// Builds libvpx (VP8 only) from the pinned upstream release for HPD-Video.Codecs.Vpx.Native.
//
//   dotnet run --file pack/prepare-libvpx.cs -- --output-root obj/VpxPack [--rid <rid>]... [--source <dir>]
//       [--windows-toolchain msvc|mingw] [--msys <dir>]
//
// The release tarball is verified against its pinned SHA-256; --source builds a local libvpx v1.17.0 tree instead, which is
// not modified. Each RID is built out of tree with upstream's configure and make. Needs make, perl, diff and a C compiler;
// x64 RIDs also need nasm (Apple's nasm is too old).
//
// Each platform builds its own RIDs: macOS both macOS RIDs, Linux its own architecture, Windows win-x64. On Windows,
// --enable-shared is refused by libvpx, so vpx.dll is linked from a static build and an export list:
//   msvc (default): run from an x64 Visual Studio developer environment. configure generates the MSBuild project, msbuild
//                   builds the static library with the static C runtime, and link makes the DLL from it and vpx.def.
//   mingw:          MSYS2's UCRT64 gcc builds libvpx.a, and gcc links the DLL with it, depending only on system DLLs.
// Both run configure and make under MSYS2 (--msys, or MSYS2_ROOT, or C:\msys64).
//
// Each library the host can load is checked for its version and for the encoder and decoder ABIs. Results land in
// <output-root>/runtimes/<rid>/native, and libvpx-manifest.json records every RID's digest. Runs into the same output root
// merge into the same manifest, and packing fails until every RID is present.

using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

const string VpxVersion = "1.17.0";
const string SourceUrl = "https://github.com/webmproject/libvpx/archive/refs/tags/v1.17.0.tar.gz";
// The digest of the release tarball, downloaded and checked against the v1.17.0 reference tree on 2026-12-22.
const string SourceSha256 = "1020f184046187baa2985dbde38e0691f49c44088bca7a1842b0236c6081dc0a";
const int EncoderAbiVersion = 39;
const int DecoderAbiVersion = 12;

// Every build's configure line, after --target and before the library kind, which Windows changes.
string[] features =
[
    "--disable-vp9", "--disable-examples", "--disable-tools", "--disable-docs", "--disable-unit-tests", "--enable-pic",
    "--enable-realtime-only", "--enable-runtime-cpu-detect", "--disable-postproc", "--disable-temporal-denoising", "--as=nasm",
];

string outputRoot = Path.GetFullPath(Option("--output-root")
    ?? throw new ArgumentException("--output-root is required so MSBuild can pack the staged libraries."));
string[] rids = [.. args.Select((value, index) => (value, index)).Where(pair => pair.value == "--rid" && pair.index + 1 < args.Length).Select(pair => args[pair.index + 1])];
string architecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
if (rids.Length == 0)
{
    rids = OperatingSystem.IsMacOS() ? ["osx-arm64", "osx-x64"] : OperatingSystem.IsWindows() ? ["win-x64"] : [$"linux-{architecture}"];
}

foreach (string rid in rids)
{
    CheckHostBuilds(rid);
}

string windowsToolchain = Option("--windows-toolchain") ?? "msvc";
if (windowsToolchain is not ("msvc" or "mingw"))
{
    throw new ArgumentException($"--windows-toolchain is msvc or mingw, not '{windowsToolchain}'.");
}

string msys = Option("--msys") ?? Environment.GetEnvironmentVariable("MSYS2_ROOT") ?? @"C:\msys64";

string source;
string sourceDescription;
string? sourceSha256 = null;
if (Option("--source") is { } local)
{
    source = Path.GetFullPath(local);
    sourceDescription = "local tree";
    if (!File.Exists(Path.Combine(source, "configure")))
    {
        throw new ArgumentException($"--source '{source}' has no configure script: it is not a libvpx tree.");
    }
}
else
{
    string tarball = await DownloadAsync(SourceUrl, Path.Combine(outputRoot, "downloads", $"libvpx-{VpxVersion}.tar.gz"));
    string digest = await Sha256Async(tarball);
    if (SourceSha256.Length != 64)
    {
        Console.Error.WriteLine($"The source is not pinned. {SourceUrl} has SHA-256 {digest}: set SourceSha256 in pack/prepare-libvpx.cs to it.");
        return 1;
    }

    if (digest != SourceSha256)
    {
        throw new InvalidOperationException($"SHA-256 mismatch for '{SourceUrl}': {digest}.");
    }

    source = Extract(tarball, Path.Combine(outputRoot, "source"));
    sourceDescription = SourceUrl;
    sourceSha256 = SourceSha256;
}

var built = new Dictionary<string, JsonObject>();
foreach (string rid in rids)
{
    built[rid] = await BuildAsync(rid);
}

foreach (string notice in new[] { "LICENSE", "PATENTS", "AUTHORS" })
{
    File.Copy(Path.Combine(source, notice), Path.Combine(outputRoot, $"libvpx-{notice}.txt"), overwrite: true);
}

await WriteManifestAsync();
return 0;

async Task<JsonObject> BuildAsync(string rid)
{
    string build = Path.Combine(outputRoot, "build", rid);
    if (Directory.Exists(build))
    {
        Directory.Delete(build, recursive: true);
    }

    Directory.CreateDirectory(build);
    var log = new BuildLog(Path.Combine(build, "hpd-build.log"));
    bool windows = rid.StartsWith("win", StringComparison.Ordinal);
    bool osx = rid.StartsWith("osx", StringComparison.Ordinal);
    bool msvc = windows && windowsToolchain == "msvc";

    // A relative path to configure keeps this machine's directories out of the build, and gives the generated MSBuild
    // projects paths that MSBuild can read (MSYS2's /c/... paths it cannot).
    string relativeSource = Path.GetRelativePath(build, source).Replace('\\', '/');
    if (Path.IsPathRooted(relativeSource) || relativeSource.Contains(' '))
    {
        throw new InvalidOperationException($"libvpx's build cannot use '{relativeSource}' as the source path: keep --source and --output-root on one drive, without spaces between them.");
    }

    var environment = new Dictionary<string, string>();
    if (windows)
    {
        // The MSYS2 login shell that runs configure and make: stay in the build directory and keep the Windows PATH,
        // where the developer environment and nasm are.
        environment["CHERE_INVOKING"] = "1";
        environment["MSYS2_PATH_TYPE"] = "inherit";
        environment["MSYSTEM"] = msvc ? "MSYS" : "UCRT64";
    }
    else if (osx)
    {
        // configure sets no minimum for darwin20 and later, which would make the host's macOS the minimum.
        environment["MACOSX_DEPLOYMENT_TARGET"] = rid == "osx-arm64" ? "11.0" : "10.15";
    }

    string target = await TargetAsync(rid, msvc);
    string[] kind = windows
        ? ["--enable-static", "--disable-shared", .. msvc ? new[] { "--enable-static-msvcrt" } : []]
        : ["--enable-shared", "--disable-static"];
    string[] configure = [$"--target={target}", .. kind, .. features];

    var tools = new List<string>();
    if (msvc)
    {
        RequireMsvcEnvironment();
        tools.Add((await RunAsync("cl", [], build, environment, log, allowFailure: true)).Error.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "cl");
    }
    else
    {
        tools.Add(FirstLine(await ShellAsync([Environment.GetEnvironmentVariable("CC") ?? "gcc", "--version"], build, environment, log)));
    }

    if (rid.EndsWith("x64", StringComparison.Ordinal))
    {
        // MSBuild runs nasm itself, from the Windows PATH rather than MSYS2's.
        tools.Add(FirstLine(msvc ? (await RunAsync("nasm", ["-v"], build, environment, log)).Output : await ShellAsync(["nasm", "-v"], build, environment, log)));
    }

    Console.WriteLine($"{rid}: configure {string.Join(' ', configure)}");
    await ShellAsync([$"{relativeSource}/configure", .. configure], build, environment, log);
    string jobs = "-j" + Environment.ProcessorCount;

    string nativeDirectory = Path.Combine(outputRoot, "runtimes", rid, "native");
    Directory.CreateDirectory(nativeDirectory);
    string fileName = osx ? "libvpx.dylib" : windows ? "vpx.dll" : "libvpx.so";
    string library = Path.Combine(nativeDirectory, fileName);

    if (msvc)
    {
        // make generates the run-time CPU detection headers, vpx.vcxproj and vpx.def; msbuild builds the one configuration.
        await ShellAsync(["make", jobs, "NO_LAUNCH_DEVENV=1"], build, environment, log);
        await RunAsync("msbuild", ["vpx.vcxproj", "-m", "-nologo", "-t:Build", "-p:Configuration=Release", "-p:Platform=x64", "-p:SolutionDir=" + build.Replace('\\', '/') + "/",
            // The generated project lives under this repo's obj/: keep MSBuild from importing the repo's Directory.*.props/targets.
            "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false", "-p:ImportDirectoryPackagesProps=false"], build, environment, log);
        string archive = Single(Path.Combine(build, "x64", "Release"), "vpx*.lib");
        string linker = Path.Combine(Environment.GetEnvironmentVariable("VCToolsInstallDir")!, "bin", "Hostx64", "x64", "link.exe");
        string output = Path.Combine(build, "vpx.dll");
        await RunAsync(linker, ["/NOLOGO", "/DLL", "/MACHINE:X64", "/LTCG", "/OPT:REF", "/OPT:ICF", "/DEF:vpx.def", "/OUT:" + output, archive], build, environment, log);
        File.Copy(output, library, overwrite: true);
    }
    else if (windows)
    {
        await ShellAsync(["make", jobs], build, environment, log);
        await ShellAsync([$"{relativeSource}/build/make/gen_msvs_def.sh", "--name=vpx", "--out=vpx.def",
            .. new[] { "vp8/exports_enc", "vp8/exports_dec", "vpx/exports_com", "vpx/exports_enc", "vpx/exports_dec" }.Select(exports => $"{relativeSource}/{exports}")], build, environment, log);
        string bin = Path.Combine(msys, "ucrt64", "bin");
        var linkEnvironment = new Dictionary<string, string> { ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH") };
        await RunAsync(Path.Combine(bin, "gcc.exe"), ["-shared", "-static", "-static-libgcc", "-o", library, "vpx.def", "-Wl,--whole-archive", "libvpx.a", "-Wl,--no-whole-archive"], build, linkEnvironment, log);
    }
    else
    {
        await ShellAsync(["make", jobs], build, environment, log);
        // The real file under upstream's versioned name, staged under the name the binding loads.
        File.Copy(Path.Combine(build, osx ? "libvpx.12.dylib" : "libvpx.so.12.1.0"), library, overwrite: true);
        if (osx)
        {
            await RunAsync("install_name_tool", ["-id", "@rpath/libvpx.dylib", library], build, environment, log);
            // Changing the load commands invalidates the ad-hoc signature, which arm64 requires.
            await RunAsync("codesign", ["--force", "--sign", "-", library], build, environment, log);
            await RunAsync("lipo", [library, "-verify_arch", rid == "osx-arm64" ? "arm64" : "x86_64"], build, environment, log);
        }
    }

    Verify(rid, library);
    string sha256 = await Sha256Async(library);
    Console.WriteLine($"{rid}: {library} {new FileInfo(library).Length} bytes sha256:{sha256}");
    return new JsonObject
    {
        ["file"] = $"runtimes/{rid}/native/{fileName}",
        ["sha256"] = sha256,
        ["configure"] = string.Join(' ', configure),
        ["tools"] = string.Join("; ", tools),
    };
}

void CheckHostBuilds(string rid)
{
    bool supported = rid switch
    {
        "osx-arm64" or "osx-x64" => OperatingSystem.IsMacOS(),
        "linux-x64" or "linux-arm64" => OperatingSystem.IsLinux() && rid == $"linux-{architecture}",
        "win-x64" => OperatingSystem.IsWindows(),
        _ => throw new ArgumentException($"Unsupported RID '{rid}'."),
    };
    if (!supported)
    {
        throw new ArgumentException($"{rid} cannot be built on this {RuntimeInformation.OSDescription} {architecture} host.");
    }
}

async Task<string> TargetAsync(string rid, bool msvc)
{
    switch (rid)
    {
        case "linux-x64":
            return "x86_64-linux-gcc";
        case "linux-arm64":
            return "arm64-linux-gcc";
        case "win-x64" when !msvc:
            return "x86_64-win64-gcc";
        case "win-x64":
            // The developer environment's Visual Studio decides the project format and toolset.
            string? visualStudio = Environment.GetEnvironmentVariable("VisualStudioVersion");
            return visualStudio?.Split('.')[0] switch
            {
                "18" => "x86_64-win64-vs18",
                _ => "x86_64-win64-vs17",
            };
        default:
            // configure names the Darwin releases it knows, 20 to 25; a newer host builds with the last of them.
            string release = FirstLine((await RunAsync("uname", ["-r"], outputRoot, null, null)).Output);
            int darwin = int.Parse(release.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);
            if (darwin < 20)
            {
                throw new InvalidOperationException($"Darwin {release} is older than libvpx's oldest arm64 target (darwin20, macOS 11).");
            }

            return $"{(rid == "osx-arm64" ? "arm64" : "x86_64")}-darwin{Math.Min(darwin, 25)}-gcc";
    }
}

void RequireMsvcEnvironment()
{
    if (Environment.GetEnvironmentVariable("VSCMD_ARG_TGT_ARCH") != "x64" || Environment.GetEnvironmentVariable("VCToolsInstallDir") is null)
    {
        throw new InvalidOperationException("win-x64 with msvc needs an x64 Visual Studio developer environment (vcvars64.bat), or pass --windows-toolchain mingw.");
    }
}

// configure, make and the other scripts: directly on Unix, in MSYS2's login shell on Windows.
async Task<string> ShellAsync(string[] command, string directory, Dictionary<string, string> environment, BuildLog log)
{
    if (command[0].EndsWith("configure", StringComparison.Ordinal))
    {
        command = ["bash", .. command];
    }

    if (!OperatingSystem.IsWindows())
    {
        return (await RunAsync(command[0], command[1..], directory, environment, log)).Output;
    }

    string bash = Path.Combine(msys, "usr", "bin", "bash.exe");
    if (!File.Exists(bash))
    {
        throw new InvalidOperationException($"'{bash}' does not exist: install MSYS2 with make, perl and diffutils, and pass --msys or set MSYS2_ROOT.");
    }

    // Git's bash, which may come first on PATH, has no make.
    return (await RunAsync(bash, ["-lc", "\"$@\"", "bash", .. command], directory, environment, log)).Output;
}

// Loads a library built for this machine and checks it is the pinned libvpx with the ABIs the binding is written for.
void Verify(string rid, string library)
{
    string host = (OperatingSystem.IsMacOS() ? "osx-" : OperatingSystem.IsWindows() ? "win-" : "linux-") + architecture;
    if (rid != host)
    {
        Console.WriteLine($"{rid}: not loadable on {host}; checked by the platform that runs it.");
        return;
    }

    IntPtr handle = NativeLibrary.Load(library);
    try
    {
        unsafe
        {
            IntPtr Export(string name) => NativeLibrary.GetExport(handle, name);

            string reported = Marshal.PtrToStringUTF8(((delegate* unmanaged[Cdecl]<IntPtr>)Export("vpx_codec_version_str"))()) ?? string.Empty;
            if (reported != $"v{VpxVersion}")
            {
                throw new InvalidOperationException($"{library} reports '{reported}', expected 'v{VpxVersion}'.");
            }

            IntPtr encoder = ((delegate* unmanaged[Cdecl]<IntPtr>)Export("vpx_codec_vp8_cx"))();
            IntPtr decoder = ((delegate* unmanaged[Cdecl]<IntPtr>)Export("vpx_codec_vp8_dx"))();
            var configDefault = (delegate* unmanaged[Cdecl]<IntPtr, byte*, uint, int>)Export("vpx_codec_enc_config_default");
            var encoderInit = (delegate* unmanaged[Cdecl]<byte*, IntPtr, byte*, CLong, int, int>)Export("vpx_codec_enc_init_ver");
            var decoderInit = (delegate* unmanaged[Cdecl]<byte*, IntPtr, void*, CLong, int, int>)Export("vpx_codec_dec_init_ver");
            var destroy = (delegate* unmanaged[Cdecl]<byte*, int>)Export("vpx_codec_destroy");

            // vpx_codec_ctx_t is 56 bytes and vpx_codec_enc_cfg_t 504.
            byte* context = stackalloc byte[64];
            byte* config = stackalloc byte[1024];
            new Span<byte>(context, 64).Clear();
            new Span<byte>(config, 1024).Clear();
            Check(configDefault(encoder, config, 0), "vpx_codec_enc_config_default");
            Check(encoderInit(context, encoder, config, new CLong(0), EncoderAbiVersion), $"encoder ABI {EncoderAbiVersion}");
            Check(destroy(context), "vpx_codec_destroy");
            new Span<byte>(context, 64).Clear();
            Check(decoderInit(context, decoder, null, new CLong(0), DecoderAbiVersion), $"decoder ABI {DecoderAbiVersion}");
            Check(destroy(context), "vpx_codec_destroy");
        }

        foreach (string export in new[] { "vpx_codec_enc_config_set", "vpx_codec_encode", "vpx_codec_get_cx_data", "vpx_codec_decode", "vpx_codec_get_frame", "vpx_codec_control_", "vpx_codec_err_to_string", "vpx_img_wrap" })
        {
            _ = NativeLibrary.GetExport(handle, export);
        }

        Console.WriteLine($"{rid}: verified v{VpxVersion}, encoder ABI {EncoderAbiVersion}, decoder ABI {DecoderAbiVersion}.");
    }
    finally
    {
        NativeLibrary.Free(handle);
    }

    void Check(int status, string what)
    {
        if (status != 0)
        {
            throw new InvalidOperationException($"{library} refused {what}: vpx_codec_err_t {status}.");
        }
    }
}

async Task WriteManifestAsync()
{
    string path = Path.Combine(outputRoot, "libvpx-manifest.json");
    JsonObject manifest = File.Exists(path) ? JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject() : new JsonObject();
    if (manifest.Count > 0 && ((string?)manifest["version"] != VpxVersion || (string?)manifest["source"] != sourceDescription || (string?)manifest["sourceSha256"] != sourceSha256))
    {
        throw new InvalidOperationException($"{path} is for another libvpx version or source; delete the output root to stage this one.");
    }

    manifest["version"] = VpxVersion;
    manifest["source"] = sourceDescription;
    manifest["sourceSha256"] = sourceSha256;
    manifest["configuration"] = "VP8 encoder and decoder only: " + string.Join(' ', features) + "; each runtime records its full configure line";
    JsonObject runtimes = manifest["runtimes"] as JsonObject ?? new JsonObject();
    foreach ((string rid, JsonObject entry) in built)
    {
        runtimes[rid] = entry;
    }

    manifest["runtimes"] = new JsonObject(runtimes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
    await File.WriteAllTextAsync(path, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    Console.WriteLine(path);
}

static async Task<string> DownloadAsync(string url, string destination)
{
    if (!File.Exists(destination))
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string partial = destination + ".partial";
        await File.WriteAllBytesAsync(partial, await FetchAsync(url));
        File.Move(partial, destination);
    }

    return destination;
}

// Three tries for a transport error: a connection that failed or dropped, or a timeout. An HTTP status is an answer and is
// not retried, and the caller checks the digest of what arrived.
static async Task<byte[]> FetchAsync(string url)
{
    using var http = new HttpClient();
    http.DefaultRequestHeaders.UserAgent.ParseAdd("HPD-RealtimeMedia-VpxPack/1.0");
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
    return Path.Combine(destination, $"libvpx-{VpxVersion}");
}

static async Task<string> Sha256Async(string path)
{
    await using FileStream stream = File.OpenRead(path);
    return Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
}

static string FirstLine(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;

static string Single(string directory, string pattern)
{
    string[] matches = Directory.Exists(directory) ? Directory.GetFiles(directory, pattern) : [];
    return matches.Length == 1 ? matches[0] : throw new InvalidOperationException($"Expected one {pattern} in '{directory}', found {matches.Length}.");
}

static async Task<(string Output, string Error)> RunAsync(string fileName, IEnumerable<string> arguments, string directory, Dictionary<string, string>? environment, BuildLog? log, bool allowFailure = false)
{
    Directory.CreateDirectory(directory);
    var start = new ProcessStartInfo(fileName) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (string argument in arguments)
    {
        start.ArgumentList.Add(argument);
    }

    foreach ((string name, string value) in environment ?? [])
    {
        start.Environment[name] = value;
    }

    string command = $"{fileName} {string.Join(' ', start.ArgumentList)}";
    Process process;
    try
    {
        process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{fileName}'.");
    }
    catch (System.ComponentModel.Win32Exception ex)
    {
        throw new InvalidOperationException($"Could not start '{fileName}': is it installed and on PATH? {ex.Message}", ex);
    }

    using (process)
    {
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        (string output, string error) = (await stdout, await stderr);
        log?.Append($"$ {command}\n{output}{error}\n");
        if (process.ExitCode != 0 && !allowFailure)
        {
            string tail = string.Join('\n', (output + error).Split('\n').TakeLast(80));
            throw new InvalidOperationException($"'{command}' failed ({process.ExitCode}){(log is null ? "" : $", full log in {log.Path}; configure's is config.log beside it")}:\n{tail}");
        }

        return (output, error);
    }
}

string? Option(string name) => args.SkipWhile(argument => argument != name).Skip(1).FirstOrDefault();

sealed class BuildLog(string path)
{
    public string Path { get; } = path;

    public void Append(string text) => File.AppendAllText(Path, text, Encoding.UTF8);
}
