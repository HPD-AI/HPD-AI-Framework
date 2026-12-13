using HPD.Agent.TypeScriptGenerator;

namespace HPD.Agent.ClientGenerator.Tests;

public sealed class TypeScriptSdkGeneratorTests
{
    [Fact]
    public async Task GeneratedTypeScriptSdk_ContainsGeneratedContractAndRuntime()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"hpd-typescript-generator-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var contractPath = Path.Combine(root, "contract.json");
            await File.WriteAllTextAsync(contractPath, CSharpSdkGeneratorTests.Contract);
            var output = Path.Combine(root, "typescript");
            var manifest = await new TypeScriptSdkGenerator().GenerateAsync(
                new TypeScriptGeneratorOptions(
                    contractPath,
                    output,
                    "@example/generated-hpd"));

            Assert.Equal("1.0", manifest.IrVersion);
            Assert.Equal(8, manifest.OperationCount);
            Assert.True(File.Exists(Path.Combine(output, "package.json")));
            Assert.True(File.Exists(Path.Combine(output, "tsconfig.json")));
            Assert.True(File.Exists(Path.Combine(output, "src", "runtime.ts")));
            Assert.True(File.Exists(Path.Combine(output, "src", "generated", "models.ts")));
            Assert.True(File.Exists(Path.Combine(output, "src", "generated", "events.ts")));
            Assert.True(File.Exists(Path.Combine(output, "src", "generated", "services.ts")));
            Assert.True(File.Exists(Path.Combine(output, "conformance.mjs")));
            Assert.True(File.Exists(Path.Combine(output, "sdk-ir.json")));
            var services = await File.ReadAllTextAsync(
                Path.Combine(output, "src", "generated", "services.ts"));
            Assert.Contains("export class AgentClient", services, StringComparison.Ordinal);
            Assert.Contains("HpdTransport", services, StringComparison.Ordinal);
            var runtime = await File.ReadAllTextAsync(
                Path.Combine(output, "src", "runtime.ts"));
            Assert.Contains("HpdSseState", runtime, StringComparison.Ordinal);
            Assert.Contains("ClientToolRegistry", runtime, StringComparison.Ordinal);
            Assert.Contains("sseMaxReconnects", runtime, StringComparison.Ordinal);
            Assert.Contains("'fell-behind'", runtime, StringComparison.Ordinal);
            Assert.Contains("if (ended) return;", runtime, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Regeneration_KeepsFilesTheGeneratorDoesNotWrite()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"hpd-typescript-generator-keep-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var contractPath = Path.Combine(root, "contract.json");
            await File.WriteAllTextAsync(contractPath, CSharpSdkGeneratorTests.Contract);
            var output = Path.Combine(root, "typescript");
            Directory.CreateDirectory(Path.Combine(output, "src", "generated"));
            Directory.CreateDirectory(Path.Combine(output, "node_modules", "typescript"));
            await File.WriteAllTextAsync(Path.Combine(output, "src", "extra.ts"), "// hand-written\n");
            await File.WriteAllTextAsync(Path.Combine(output, "package-lock.json"), "{}\n");
            await File.WriteAllTextAsync(Path.Combine(output, "node_modules", "typescript", "package.json"), "{}\n");
            await File.WriteAllTextAsync(Path.Combine(output, "src", "generated", "stale.ts"), "// stale\n");
            // The test contract has no session operations, so the session client files are stale here.
            await File.WriteAllTextAsync(Path.Combine(output, "src", "client.ts"), "// stale\n");

            await new TypeScriptSdkGenerator().GenerateAsync(
                new TypeScriptGeneratorOptions(contractPath, output, "@example/generated-hpd"));

            Assert.Equal("// hand-written\n", await File.ReadAllTextAsync(Path.Combine(output, "src", "extra.ts")));
            Assert.True(File.Exists(Path.Combine(output, "package-lock.json")));
            Assert.True(File.Exists(Path.Combine(output, "node_modules", "typescript", "package.json")));
            Assert.False(File.Exists(Path.Combine(output, "src", "generated", "stale.ts")));
            Assert.False(File.Exists(Path.Combine(output, "src", "client.ts")));
            Assert.True(File.Exists(Path.Combine(output, "src", "generated", "models.ts")));
            var package = await File.ReadAllTextAsync(Path.Combine(output, "package.json"));
            Assert.DoesNotContain("./voice", package, StringComparison.Ordinal);
            Assert.DoesNotContain("@hpd/realtime-media-client", package, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task HostPrefixedOperationIds_AreAccepted()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"hpd-typescript-generator-prefix-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var contractPath = Path.Combine(root, "contract.json");
            await File.WriteAllTextAsync(
                contractPath,
                CSharpSdkGeneratorTests.Contract.Replace(
                    "\"operationId\": \"",
                    "\"operationId\": \"test-host.",
                    StringComparison.Ordinal));

            var manifest = await new TypeScriptSdkGenerator().GenerateAsync(
                new TypeScriptGeneratorOptions(
                    contractPath,
                    Path.Combine(root, "typescript"),
                    "@example/generated-hpd"));

            Assert.Equal(8, manifest.OperationCount);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
