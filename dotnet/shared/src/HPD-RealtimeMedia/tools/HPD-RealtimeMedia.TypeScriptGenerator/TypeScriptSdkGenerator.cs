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
    public const string GeneratorVersion = "0.1.0";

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
        foreach (string source in new[] { "src/http.ts", "src/call.ts", "src/index.ts", "test/call.test.mjs", "test/fake-webrtc.mjs" })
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

    private const string Header = "// Generated by HPD.RealtimeMedia.Sdk.TypeScript from the hpd-realtime-media-v2 contract. Do not edit.\n";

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
          "description": "Browser client for HPD realtime media audio calls (WebRtcAudioCallEndpoint).",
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

        Browser client for HPD realtime media audio calls. It talks to a `WebRtcAudioCallEndpoint`
        (mapped in ASP.NET Core with `AddWebRtc` and `MapAudioCalls`) and handles everything after
        the first offer: the call id, trickled candidates, ICE restart with the same call,
        reconnection, microphone and playback, stats, DTMF, and typed errors.

        ```ts
        import { RealtimeAudioCall, RealtimeMediaError } from '{{manifest.PackageName}}';

        try {
          const call = await RealtimeAudioCall.connect({ endpoint: '/offer' });
          call.on('state', state => console.log(state)); // new, connecting, connected, disconnected, failed, closed
          const stats = await call.stats();              // roundTripTime, packetsLost, jitter, ...
          await call.sendDtmf('1234#');                  // RFC 4733 digits through RTCDTMFSender
          await call.close();                            // tells the server (DELETE), then closes
        } catch (error) {
          if (error instanceof RealtimeMediaError && error.reason === 'busy') {
            // The server is at its call limit.
          }
        }
        ```

        `close()` first sends the hang-up (`DELETE` with the call id, `keepalive` so it outlives the
        page), so the server ends the call at once; the hang-up is best effort and never makes
        `close()` reject. `sendDtmf(tones, durationMs = 100, gapMs = 70)` plays digits through the
        browser's `RTCDTMFSender` as RFC 4733 telephone events, which the server reads with
        `ReadDtmfAsync`; it throws a `RealtimeMediaError` with reason `dtmf_unavailable` when the call
        is closed, only receives, or negotiated no telephone-event. The signaling operations
        (`sendOffer`, `sendCandidates`, `hangUp`) and models
        are generated from the `{{manifest.ContractVersion}}` contract; `RealtimeAudioCall` is the
        hand-written runtime.

        - Generator: `{{manifest.GeneratorVersion}}`
        - IR: `{{manifest.IrVersion}}`
        - OpenAPI SHA-256: `{{manifest.SourceOpenApiSha256}}`
        - IR SHA-256: `{{manifest.IrSha256}}`
        - Reasons: {{string.Join(", ", manifest.Reasons.Select(reason => $"`{reason}`"))}}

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
