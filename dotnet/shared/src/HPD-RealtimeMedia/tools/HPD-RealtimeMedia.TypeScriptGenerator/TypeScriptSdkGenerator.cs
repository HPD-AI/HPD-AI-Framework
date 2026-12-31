using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.RealtimeMedia.Sdk.Contract;

namespace HPD.RealtimeMedia.Sdk.TypeScript;

/// <summary>Options for <see cref="TypeScriptSdkGenerator"/>.</summary>
public sealed record TypeScriptGeneratorOptions(string InputPath, string OutputDirectory, string PackageName);

/// <summary>What a generation produced; written to <c>hpd-client.generated.json</c>.</summary>
public sealed record TypeScriptGenerationManifest(
    string GeneratorVersion,
    string IrVersion,
    string PackageName,
    string ContractVersion,
    string SourceOpenApiSha256,
    string IrSha256,
    int Operations,
    int Models,
    IReadOnlyList<string> Reasons);

/// <summary>
/// Generates the TypeScript client: models and signaling operations from the IR, plus the
/// hand-written WebRTC runtime copied from the client package.
/// </summary>
public sealed class TypeScriptSdkGenerator
{
    /// <summary>The generator version stamped into the IR and manifest.</summary>
    public const string GeneratorVersion = "0.2.2";

    /// <summary>Where the client's tests find the shared conformance fixtures, relative to the package.</summary>
    public const string ConformanceFixtures = "../../dotnet/shared/src/HPD-RealtimeMedia/contracts/conformance/signaling.json";

    /// <summary>Reads the contract and returns every file of the package, by relative path.</summary>
    public static async Task<(SortedDictionary<string, string> Files, TypeScriptGenerationManifest Manifest)> RenderAsync(
        TypeScriptGeneratorOptions options,
        CancellationToken cancellationToken = default)
    {
        RealtimeMediaSdkIr ir = await OpenApiContractReader.ReadAsync(options.InputPath, GeneratorVersion, cancellationToken).ConfigureAwait(false);
        string irJson = RealtimeMediaSdkIrWriter.Write(ir);
        var manifest = new TypeScriptGenerationManifest(
            GeneratorVersion,
            ir.IrVersion,
            options.PackageName,
            ir.Api.ApiVersion,
            ir.SourceOpenApiSha256,
            "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(irJson))).ToLowerInvariant(),
            ir.Operations.Count,
            ir.Types.Count,
            ir.Problem.Reasons);

        var files = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["package.json"] = RenderPackage(options.PackageName),
            ["tsconfig.json"] = TsConfig,
            [".gitignore"] = "dist/\nnode_modules/\n",
            ["README.md"] = RenderReadme(manifest),
            ["hpd-client.generated.json"] = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }) + "\n",
            ["sdk-ir.json"] = irJson,
            ["src/generated/models.ts"] = RenderModels(ir),
            ["src/generated/services.ts"] = RenderServices(ir),
            ["src/generated/index.ts"] = Header + "export * from './models.js';\nexport * from './services.js';\n",
            ["conformance.mjs"] = Conformance
        };
        foreach (string source in SdkSources)
        {
            files[source] = ReadSdkSource(source);
        }

        return (files, manifest);
    }

    /// <summary>Generates the package into <see cref="TypeScriptGeneratorOptions.OutputDirectory"/>, replacing generated files atomically.</summary>
    public async Task<TypeScriptGenerationManifest> GenerateAsync(TypeScriptGeneratorOptions options, CancellationToken cancellationToken = default)
    {
        (SortedDictionary<string, string> files, TypeScriptGenerationManifest manifest) = await RenderAsync(options, cancellationToken).ConfigureAwait(false);
        string destination = Path.GetFullPath(options.OutputDirectory);
        string staging = destination + $".staging-{Environment.ProcessId}-{Guid.NewGuid():N}";
        Directory.CreateDirectory(staging);
        try
        {
            foreach (KeyValuePair<string, string> file in files)
            {
                string path = Path.Combine(staging, file.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, file.Value, cancellationToken).ConfigureAwait(false);
            }

            // Generated files are replaced in place; node_modules and dist are left alone.
            foreach (KeyValuePair<string, string> file in files)
            {
                string target = Path.Combine(destination, file.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(Path.Combine(staging, file.Key), target, overwrite: true);
            }
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }

        return manifest;
    }

    /// <summary>The hand-written runtime and its tests, each also an embedded resource of this project.</summary>
    private static readonly string[] SdkSources =
    [
        "src/http.ts",
        "src/types.ts",
        "src/call.ts",
        "src/sources.ts",
        "src/playback.ts",
        "src/stats.ts",
        "src/queue.ts",
        "src/candidates.ts",
        "src/dtmf.ts",
        "src/control.ts",
        "src/browser.ts",
        "src/index.ts",
        "test/call.test.mjs",
        "test/media.test.mjs",
        "test/control.test.mjs",
        "test/fake-webrtc.mjs",
        "test/chromium.mjs",
        "test/chromium-peer.js",
    ];

    private const string Header = "// Generated by HPD.RealtimeMedia.Sdk.TypeScript from the hpd-realtime-media-v3 contract. Do not edit.\n";

    private static string RenderModels(RealtimeMediaSdkIr ir)
    {
        var builder = new StringBuilder(Header);
        foreach (RealtimeMediaTypeDefinitionIr type in ir.Types)
        {
            builder.Append('\n');
            Doc(builder, type.Schema.Description, string.Empty);
            if (type.Schema.Kind == "enum")
            {
                builder.Append("export type ").Append(type.ComponentId).Append(" =\n");
                builder.Append(string.Join("\n", type.Schema.EnumValues!.Select(value => $"  | {Literal(value)}"))).Append(";\n\n");
                builder.Append("/** Every `").Append(type.ComponentId).Append("` value, in contract order. */\n");
                builder.Append("export const ").Append(type.ComponentId).Append("Values = [\n");
                builder.Append(string.Join("", type.Schema.EnumValues!.Select(value => $"  {Literal(value)},\n"))).Append("] as const;\n");
            }
            else if (type.Schema.Kind == "object")
            {
                builder.Append("export interface ").Append(type.ComponentId).Append(" {\n");
                foreach (RealtimeMediaPropertyIr property in type.Schema.Properties!)
                {
                    Doc(builder, property.Type.Description, "  ");
                    builder.Append("  ").Append(PropertyName(property.Name)).Append(property.Required ? ": " : "?: ").Append(TypeOf(property.Type)).Append(";\n");
                }

                builder.Append("}\n");
            }
            else
            {
                builder.Append("export type ").Append(type.ComponentId).Append(" = ").Append(TypeOf(type.Schema)).Append(";\n");
            }
        }

        return builder.ToString();
    }

    private static string RenderServices(RealtimeMediaSdkIr ir)
    {
        var builder = new StringBuilder(Header);
        builder.Append("import { sendSignaling } from '../http.js';\n");
        builder.Append("import type { SignalingOptions } from '../http.js';\n");
        string[] modelImports = [.. ir.Operations
            .SelectMany(operation => new[] { operation.RequestType, operation.SuccessType })
            .Where(type => type?.Kind == "reference")
            .Select(type => type!.Reference!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
        builder.Append("import type { ").Append(string.Join(", ", modelImports)).Append(" } from './models.js';\n\n");
        builder.Append("/** The path every operation shares; the default endpoint. */\n");
        builder.Append("export const signalingPath = ").Append(Literal(ir.Operations[0].Path)).Append(";\n");
        foreach (RealtimeMediaOperationIr operation in ir.Operations)
        {
            string name = char.ToLowerInvariant(operation.OperationId[0]) + operation.OperationId[1..];
            string result = operation.SuccessType is null ? "void" : TypeOf(operation.SuccessType);
            builder.Append('\n');
            builder.Append("/**\n * ").Append(operation.Summary.Replace("*/", "*\\/", StringComparison.Ordinal)).Append('\n');
            builder.Append(" *\n * `").Append(operation.Method).Append(' ').Append(operation.Path).Append("`; refusals (")
                .Append(string.Join(", ", operation.ProblemStatuses)).Append(") throw `RealtimeMediaError` with the server's reason.\n */\n");
            builder.Append("export function ").Append(name).Append("(options: SignalingOptions, body: ").Append(TypeOf(operation.RequestType))
                .Append(", signal?: AbortSignal): Promise<").Append(result).Append("> {\n");
            builder.Append("  return sendSignaling<").Append(result).Append(">(options, signalingPath, ").Append(Literal(operation.Method))
                .Append(", body, ").Append(operation.SuccessStatus).Append(", signal);\n}\n");
        }

        return builder.ToString();
    }

    private static string TypeOf(RealtimeMediaTypeIr type)
    {
        string core = type.Kind switch
        {
            "reference" => type.Reference!,
            "enum" => string.Join(" | ", type.EnumValues!.Select(Literal)),
            "array" => Wrap(TypeOf(type.ItemType!)) + "[]",
            "object" => "Record<string, unknown>",
            "primitive" => type.Primitive switch
            {
                "string" => "string",
                "integer" or "number" => "number",
                "boolean" => "boolean",
                _ => throw new InvalidDataException($"Unsupported primitive '{type.Primitive}'.")
            },
            _ => throw new InvalidDataException($"Unsupported kind '{type.Kind}'.")
        };
        return type.Nullable ? core + " | null" : core;

        static string Wrap(string value) => value.Contains(' ', StringComparison.Ordinal) ? $"({value})" : value;
    }

    private static string PropertyName(string name) =>
        name.All(c => char.IsLetterOrDigit(c) || c is '_' or '$') && !char.IsDigit(name[0]) ? name : Literal(name);

    private static string Literal(string value) => "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";

    private static void Doc(StringBuilder builder, string? text, string indent)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        string[] lines = text.Replace("*/", "*\\/", StringComparison.Ordinal).Split('\n');
        if (lines.Length == 1)
        {
            builder.Append(indent).Append("/** ").Append(lines[0].Trim()).Append(" */\n");
            return;
        }

        builder.Append(indent).Append("/**\n");
        foreach (string line in lines)
        {
            builder.Append(indent).Append(" * ").Append(line.Trim()).Append('\n');
        }

        builder.Append(indent).Append(" */\n");
    }

    private static string RenderPackage(string packageName) =>
        $$"""
        {
          "name": "{{packageName}}",
          "version": "{{GeneratorVersion}}",
          "description": "Browser client for HPD realtime media calls: voice, camera and screen (WebRtcCallEndpoint).",
          "type": "module",
          "main": "./dist/index.js",
          "types": "./dist/index.d.ts",
          "exports": {
            ".": {
              "types": "./dist/index.d.ts",
              "import": "./dist/index.js"
            }
          },
          "files": ["dist", "README.md", "sdk-ir.json", "hpd-client.generated.json"],
          "scripts": {
            "clean": "rm -rf dist",
            "build": "npm run clean && tsc",
            "test": "npm run build && node --test test/*.test.mjs && npm run conformance",
            "conformance": "node conformance.mjs {{ConformanceFixtures}}",
            "check": "npm run test",
            "prepublishOnly": "npm run check"
          },
          "sideEffects": false,
          "devDependencies": {
            "typescript": "^5.9.0"
          },
          "engines": {
            "node": ">=20.0.0"
          },
          "license": "FSL-1.1-ALv2"
        }

        """;

    private static string RenderReadme(TypeScriptGenerationManifest manifest) =>
        $$"""
        # {{manifest.PackageName}}

        Browser client for HPD realtime media calls: voice, camera and screen. It talks to a
        `WebRtcCallEndpoint` (mapped in ASP.NET Core with `AddWebRtc` and `MapCalls`) and handles
        everything after the first offer: the call id, trickled candidates, renegotiation, ICE restart with
        the same call, reconnection, capture, playback, statistics, DTMF, and typed errors.

        ```ts
        import { RealtimeCall, RealtimeMediaError } from '{{manifest.PackageName}}';

        try {
          const call = await RealtimeCall.connect({
            endpoint: '/offer',
            camera: true,                  // false by default
            receiveVideo: true,            // false by default
            videoElement,                  // plays the server's voice and camera or avatar
            screenElement,                 // plays the server's screen
            on: {
              error: error => console.warn(error.reason),
              local: ({ kind, stream }) => { if (kind === 'video') selfView.srcObject = stream; },
              playback: state => { playButton.hidden = state !== 'blocked'; },
            },
          });
          playButton.onclick = () => call.startPlayback();
          cameraButton.onclick = () => call.setCamera(!call.localCamera);
          shareButton.onclick = () => call.localScreen ? call.stopScreenShare() : call.shareScreen();
          // later: await call.close();
        } catch (error) {
          if (error instanceof RealtimeMediaError && error.reason === 'busy') {
            // The server is at its call limit.
          }
        }
        ```

        The server accepts video only when it enables it. Without `camera`, `receiveVideo` or a screen share
        the client offers audio only.

        ## Options

        | Option | Default | |
        |---|---|---|
        | `microphone` | `true` | `true`, `getUserMedia` constraints, a `MediaStream`, or `false` |
        | `camera` | `false` | the same |
        | `receiveAudio` | `true` | `false`: no audio section unless there is a microphone, and elements play muted |
        | `receiveVideo` | `false` | receive the server's camera or avatar, and its screen |
        | `videoElement` | | plays the voice and the camera; no audio element is made, and a `playback` element is not used |
        | `screenElement` | | plays the server's screen |
        | `playback` | `true` | a hidden audio element, or your own; `false`: the client plays nothing, in no element |
        | `on` | | handlers subscribed before `connect` does anything |

        `connect` rejects at once when nothing would be offered. `iceServers`, `headers`, `fetch`, `gatheringTimeoutMs`, `reconnect`, `closeOnPageHide`,
        `createPeerConnection`, `getUserMedia` and `getDisplayMedia` are there as well.

        ## Turning things on and off

        `setCamera(value)` and `setMicrophone(value)` take what the option takes. `shareScreen()` must be
        called from a click; `stopScreenShare()` ends it, as does the browser's own "Stop sharing".

        - Capture starts in the call that asks for it. Negotiations run one after another, and each promise
          resolves when the server has the newest state.
        - Off stops the track, so the camera light goes out. A stream you passed in is detached, never stopped.
        - `true` opens what was used last, on the same device.
        - If turning something on fails, its track is stopped and the promise rejects.
        - `localCamera` and `localScreen` are for a self view; `local` events (`{ kind, stream | null }`, kind
          `audio`, `video` or `screen`) report every change, also a camera that was unplugged.

        `setReceiveVideo(true)` and `setReceiveAudio(false)` change during the call what `receiveVideo` and
        `receiveAudio` set at `connect`. Sections are added or change direction and are offered; ICE is not
        restarted and the voice goes on.

        ## Asking for less

        ```ts
        call.setVideoRequest('camera', { maxWidth: 640, maxHeight: 360 });
        call.setVideoRequest('screen', { paused: true });
        call.setVideoRequest('screen', {});   // everything again
        ```

        A request is the whole wish for one of the server's pictures (`maxWidth`, `maxHeight`, `maxFrameRate`,
        `paused`): the newest one wins, it is kept before there is a picture, and it is sent again when the
        call starts over. Nothing is measured from the page's elements.

        The server asks in the same way, and the client follows with `setParameters`: it sends a smaller
        picture or fewer frames, or nothing while the server's application does not read the picture. This
        goes over the data channel `hpd` (negotiated, id 100), which the client opens on calls with video.
        A size is the most that is sent: a browser that has made its picture smaller by itself, for its link or
        its processor, scales down from there and can send fewer pixels for a while.

        ## The server's media

        `track` events are `{ kind, stream | null }`: `audio`, `video` or `screen`. They fire when media of
        that kind first arrives, and with `null` when the server stops sending on it. A server that only
        stops writing changes nothing: the last picture stays. `remoteAudio`, `remoteVideo` and
        `remoteScreen` hold the same streams. The voice and the camera are in step because the server sends
        them as one stream; the screen is its own.

        A browser may refuse to play without a click. `playback` then says `blocked`; call
        `call.startPlayback()` from a click, and it says `playing`.

        ## Refusals and restarts

        When the server rejects video, the call goes on as audio: the camera or screen is stopped,
        `videoRefused` is true, `error` raises `media_not_supported`, and `setCamera(true)` and
        `shareScreen()` reject with it. `audioRefused` is the same for audio, and `setMicrophone(true)` offers
        a new section. When the answer rejects everything, `connect` rejects with `media_not_supported`; a
        server that can take nothing in an offer refuses it with its own reason, such as `no_common_codec`
        for a video-only page at a server without video.

        A dropped connection restarts ICE on the same call. If the server has lost the call, the client
        starts over under the same id with the same sections and live tracks. A camera or microphone it
        opened that ended meanwhile is opened again; a screen is not, since sharing needs a click.

        ## Statistics, DTMF, closing

        `stats()` returns `{ roundTripTime, audio, video, screen }`. `audio` has `receivedPackets`,
        `lostPackets`, `droppedPackets`, `sentPackets`, `jitter` and `codec`. `video` and `screen` each have
        `inbound` (frames, dropped frames, keyframes, freezes, size, frame rate, bitrate, codec) and
        `outbound`, with the captured `source` and an `encodings` list of one. Times are in seconds, counters
        never go back during a call, and `bitrate` is measured between two `stats()` calls.

        `sendDtmf(tones, durationMs = 100, gapMs = 70)` plays digits through the browser's `RTCDTMFSender` as
        RFC 4733 telephone events, which the server reads with `call.Dtmf.ReadAsync`; it throws a
        `RealtimeMediaError` with reason `dtmf_unavailable` when the call is closed, sends no audio, or
        negotiated no telephone-event. `close()` first sends the hang-up (`DELETE` with the call id,
        `keepalive` so it outlives the page), so the server ends the call at once; the hang-up is best effort
        and never makes `close()` reject.

        ## Where browsers differ

        The client decides by what a browser reports, not by its name.

        - To scale down to the size the server asks for, it needs the size of the captured picture. It reads it from the
          `media-source` report of `getStats()`; a browser without that report is asked for the track's settings.
        - Firefox: the build on the CI's Linux runner offers no H.264. Safari offers H.264 before VP8. A server
          with VP8, HPD's default, works with both; one with H.264 alone gets no video from a Firefox without it.
        - Turning an encoding off (`active: false`), which a pause uses, stopped the picture in Chrome, Firefox 161
          and Safari 27.2, measured between two connections in one page.
        - The CI has one call with Firefox and one with Safari. Nothing else is verified in them.

        ## What does not work

        The server receives one size of each picture: the client sends no simulcast. Data channels of your own on
        the same connection get no answer.

        ## A page with its own `RTCPeerConnection`

        The server tells sections apart by kind and order: the first video section is the camera, the second
        the screen. Such a page must add the camera section before the screen section, and turn a camera off
        by changing the transceiver's `direction`, not by calling `stop()`. Lip sync, and turning video off
        and on, are verified in Chromium only. Without the data channel `hpd` such a page is asked nothing and
        sends as it decides; the server still drops what it does not want.

        ## Breaking changes from 0.2.2

        - `track` gives `{ kind, stream }` instead of a `MediaStream`, fires when media arrives rather than
          when the offer is answered, and also reports the end.
        - `stats()` returns `{ roundTripTime, audio, video, screen }`; `packetsLost`, `jitter`,
          `packetsReceived`, `packetsSent` and `codec` are now in `audio` (`lostPackets`, `jitter`,
          `receivedPackets`, `sentPackets`, `codec`).
        - `remoteAudio` is a stream of the voice's track alone, not the server's stream.
        - A `microphone` stream sends its first audio track only, and a stream without one is refused.
        - `ontrack` is no longer used: sections are offered with `addTransceiver` and read by the reference
          kept, so a custom `createPeerConnection` must provide transceivers.
        - On a call with video the client opens the data channel `hpd`, so a custom `createPeerConnection`
          must provide `createDataChannel`, and `RTCRtpSender.getParameters` and `setParameters`.
        - A camera or screen is sent only while the server's application reads it (contract 3.2.0).

        ## Contract

        The signaling operations (`sendOffer`, `sendCandidates`, `hangUp`) and models are generated from the
        `{{manifest.ContractVersion}}` contract; `RealtimeCall` is the hand-written runtime.

        - Generator: `{{manifest.GeneratorVersion}}`
        - IR: `{{manifest.IrVersion}}`
        - OpenAPI SHA-256: `{{manifest.SourceOpenApiSha256}}`
        - IR SHA-256: `{{manifest.IrSha256}}`
        - Reasons: {{string.Join(", ", manifest.Reasons.Select(reason => $"`{reason}`"))}}

        ## Tests

        `npm test` builds, runs the tests against a scripted peer connection, and runs the signaling fixtures.
        The page-to-page test in real Chromium is separate and needs Playwright with its Chromium, which this
        package does not depend on:

        ```bash
        npm run build && node test/chromium.mjs
        ```

        """;

    private const string TsConfig =
        """
        {
          "compilerOptions": {
            "target": "ES2022",
            "module": "ESNext",
            "moduleResolution": "Bundler",
            "lib": ["ES2022", "DOM", "DOM.Iterable"],
            "declaration": true,
            "sourceMap": false,
            "outDir": "./dist",
            "rootDir": "./src",
            "strict": true,
            "noUncheckedIndexedAccess": true,
            "skipLibCheck": true,
            "forceConsistentCasingInFileNames": true,
            "isolatedModules": true
          },
          "include": ["src/**/*"]
        }

        """;

    private const string Conformance =
        """
        // Generated: runs the shared signaling fixtures against this client's built output. Every
        // client language has a runner like this over the same fixture file.
        import assert from 'node:assert/strict';
        import fs from 'node:fs';
        import { errorFromResponse, hangUp, sendOffer, sendCandidates } from './dist/index.js';

        const operations = { SendOffer: sendOffer, SendCandidates: sendCandidates, HangUp: hangUp };

        const document = JSON.parse(fs.readFileSync(process.argv[2], 'utf8'));
        let count = 0;
        for (const fixture of document.fixtures) {
          if (fixture.kind === 'refusal') {
            const error = errorFromResponse(fixture.status, fixture.contentType, fixture.body);
            assert.equal(error.reason, fixture.expectedReason, fixture.name);
            assert.equal(error.status, fixture.status, fixture.name);
          } else if (fixture.kind === 'request') {
            let sent;
            const fetch = async (url, init) => {
              sent = { url, method: init.method, body: JSON.parse(init.body) };
              return new Response(fixture.responseStatus === 204 ? null : fixture.responseBody, { status: fixture.responseStatus, headers: { 'content-type': fixture.responseContentType ?? 'application/json' } });
            };
            const send = operations[fixture.operation];
            assert.ok(send, `${fixture.name}: unknown operation '${fixture.operation}'`);
            let result;
            let error;
            try {
              result = await send({ endpoint: fixture.endpoint, fetch }, fixture.input);
            } catch (caught) {
              error = caught;
            }
            assert.deepEqual(sent, { url: fixture.endpoint, method: fixture.expectedMethod, body: fixture.expectedBody }, fixture.name);
            if (fixture.expectedReason) {
              assert.ok(error, `${fixture.name}: expected a refusal`);
              assert.equal(error.reason, fixture.expectedReason, fixture.name);
              assert.equal(error.status, fixture.responseStatus, fixture.name);
            } else {
              if (error) throw error;
              assert.deepEqual(result ?? null, fixture.expectedResult ?? null, fixture.name);
            }
          } else {
            throw new Error(`Unknown fixture kind '${fixture.kind}'.`);
          }
          count++;
        }
        console.log(`conformance: ${count} fixtures passed`);

        """;

    private static string ReadSdkSource(string name)
    {
        using Stream stream = typeof(TypeScriptSdkGenerator).Assembly.GetManifestResourceStream("SdkSource." + name)
            ?? throw new InvalidOperationException($"Missing TypeScript SDK source '{name}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
