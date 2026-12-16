namespace HPD.Agent.Tests.Skills;

public sealed class DirectorySkillSourceTests
{
    [Fact]
    public async Task StrictImport_ReadsDescriptionsAndPinsResourceSnapshot()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "references"));
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "SKILL.md"), """
            ---
            id: analysis
            name: data_analysis
            description: Provides data analysis guidance.
            version: 1
            ---
            Validate the dataset before analysis.
            """);
        var resourcePath = Path.Combine(directory.Path, "references", "guide.md");
        await File.WriteAllTextAsync(resourcePath, "Version one.");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "skill.json"), """
            { "resources": { "references/guide.md": "Reads the validation guide." } }
            """);
        var source = new DirectorySkillSource(directory.Path);

        var first = Assert.Single(await source.GetSkillsAsync(Context(), default));
        var firstResource = Assert.IsType<ContentStoreSkillResource>(Assert.Single(first.Capabilities));
        await File.WriteAllTextAsync(resourcePath, "Version two.");
        var second = Assert.Single(await source.GetSkillsAsync(Context(), default));
        var secondResource = Assert.IsType<ContentStoreSkillResource>(Assert.Single(second.Capabilities));

        Assert.Equal("Version one.", await firstResource.ReadAsync(null!, default));
        Assert.Equal("Version two.", await secondResource.ReadAsync(null!, default));
        Assert.Equal("Validate the dataset before analysis.", await first.Instructions(null!, default));
    }

    [Fact]
    public async Task StrictImport_RejectsUndescribedResource()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "references"));
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "SKILL.md"), """
            ---
            name: data_analysis
            description: Provides data analysis guidance.
            ---
            Validate the dataset.
            """);
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "references", "guide.md"), "Guide.");
        var source = new DirectorySkillSource(directory.Path, SkillDirectoryImportMode.Strict);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await source.GetSkillsAsync(Context(), default));

        Assert.Contains("requires a description", exception.Message);
    }

    [Theory]
    [InlineData("{\"description\":\"Runs the script.\",\"runtime\":\"python\"}", "parameters")]
    [InlineData("{\"description\":\"Runs the script.\",\"runtime\":\"python\",\"parameters\":[]}", "must be an object")]
    [InlineData("{\"description\":\"\",\"runtime\":\"python\",\"parameters\":{}}", "description")]
    [InlineData("{\"description\":\"Runs the script.\",\"runtime\":\"python\",\"parameters\":{},\"requiresPermission\":\"yes\"}", "requiresPermission")]
    public async Task Import_RejectsMalformedScriptMetadataWithActionableDiagnostic(
        string scriptMetadata,
        string expected)
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "scripts"));
        await WriteSkillAsync(directory.Path, "malformed_skill");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "scripts", "run.py"), "print('ok')");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "skill.json"), $$"""
            {
              "scripts": {
                "scripts/run.py": {{scriptMetadata}}
              }
            }
            """);
        var source = new DirectorySkillSource(directory.Path);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await source.GetSkillsAsync(Context(), default));

        Assert.Contains("skill.json", exception.Message);
        Assert.Contains("scripts/run.py", exception.Message);
        Assert.Contains(expected, exception.Message);
    }

    [Fact]
    public async Task Import_RejectsInvalidModelFacingSkillName()
    {
        using var directory = new TemporaryDirectory();
        await WriteSkillAsync(directory.Path, "data analysis");
        var source = new DirectorySkillSource(directory.Path);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await source.GetSkillsAsync(Context(), default));

        Assert.Contains("SKILL.md", exception.Message);
        Assert.Contains("data analysis", exception.Message);
    }

    [Fact]
    public async Task Import_RejectsScriptFilenameThatDerivesInvalidCapabilityName()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "scripts"));
        await WriteSkillAsync(directory.Path, "valid_skill");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "scripts", "2fa.py"), "print('ok')");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "skill.json"), """
            {
              "scripts": {
                "scripts/2fa.py": {
                  "description": "Runs the two-factor verification script.",
                  "runtime": "python",
                  "parameters": {
                    "type": "object",
                    "properties": {},
                    "required": [],
                    "additionalProperties": false
                  }
                }
              }
            }
            """);
        var source = new DirectorySkillSource(directory.Path);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await source.GetSkillsAsync(Context(), default));

        Assert.Contains("scripts/2fa.py", exception.Message);
        Assert.Contains("invalid model-facing capability name", exception.Message);
    }

    [Fact]
    public async Task CompatibilityImport_DerivesDescriptionsAndRuntimeWithoutExecutingScript()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "scripts"));
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "SKILL.md"), """
            ---
            name: data_analysis
            description: Provides data analysis guidance.
            ---
            Normalize before analysis.
            """);
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "scripts", "normalize.py"), "raise Exception('must not run')");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "skill.json"), """
            {
              "scripts": {
                "scripts/normalize.py": {
                  "description": "Normalizes the active dataset.",
                  "runtime": "python",
                  "parameters": {
                    "type": "object",
                    "properties": {},
                    "required": [],
                    "additionalProperties": false
                  }
                }
              }
            }
            """);
        var source = new DirectorySkillSource(directory.Path, SkillDirectoryImportMode.Compatibility);

        var skill = Assert.Single(await source.GetSkillsAsync(Context(), default));
        var script = Assert.IsType<SkillScript>(Assert.Single(skill.Capabilities));

        Assert.Equal("python", script.Reference.Runtime);
        Assert.True(script.RequiresPermission);
    }

    [Fact]
    public async Task Import_ResolvesRootConfinedContractSidecar()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "scripts"));
        Directory.CreateDirectory(Path.Combine(directory.Path, "contracts"));
        await WriteSkillAsync(directory.Path, "sidecar_skill");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "scripts", "summarize.py"), "print('ok')");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "contracts", "SummarizeInput.schema.json"), """
            {
              "type": "object",
              "properties": {
                "inputFile": { "type": "string" },
                "limit": { "type": "integer", "default": 20 }
              },
              "required": ["inputFile"],
              "additionalProperties": false
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "skill.json"), """
            {
              "scripts": {
                "scripts/summarize.py": {
                  "description": "Summarizes a file.",
                  "runtime": "python",
                  "parameters": {
                    "$hpdContract": "contracts/SummarizeInput.schema.json"
                  }
                }
              }
            }
            """);

        var skill = Assert.Single(await new DirectorySkillSource(directory.Path)
            .GetSkillsAsync(Context(), default));
        var script = Assert.IsType<SkillScript>(Assert.Single(skill.Capabilities));

        Assert.Equal("string", script.InputContract.JsonSchema
            .GetProperty("properties")
            .GetProperty("inputFile")
            .GetProperty("type")
            .GetString());
    }

    [Theory]
    [InlineData("../outside.schema.json")]
    [InlineData("https://example.com/input.schema.json")]
    [InlineData("/tmp/input.schema.json")]
    public async Task Import_RejectsContractSidecarOutsideSkillRoot(string contractReference)
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "scripts"));
        await WriteSkillAsync(directory.Path, "sidecar_skill");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "scripts", "summarize.py"), "print('ok')");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "skill.json"), $$"""
            {
              "scripts": {
                "scripts/summarize.py": {
                  "description": "Summarizes a file.",
                  "runtime": "python",
                  "parameters": {
                    "$hpdContract": "{{contractReference}}"
                  }
                }
              }
            }
            """);

        var source = new DirectorySkillSource(directory.Path);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await source.GetSkillsAsync(Context(), default));
    }

    [Fact]
    public async Task Import_AcceptsUtf8BomAndDiscoversMultipleSkillsDeterministically()
    {
        using var directory = new TemporaryDirectory();
        await WriteSkillAsync(Path.Combine(directory.Path, "z-skill"), "z_skill", bom: true);
        await WriteSkillAsync(Path.Combine(directory.Path, "a-skill"), "a_skill");
        var source = new DirectorySkillSource(directory.Path);

        var skills = await source.GetSkillsAsync(Context(), default);

        Assert.Equal(["a_skill", "z_skill"], skills.Select(skill => skill.Name));
    }

    [Theory]
    [InlineData("|", "First line.\nSecond line.")]
    [InlineData(">", "First line. Second line.")]
    public async Task Import_ParsesYamlBlockScalarDescriptions(string indicator, string expected)
    {
        using var directory = new TemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "SKILL.md"), $$"""
            ---
            name: block_scalar
            description: {{indicator}}
              First line.
              Second line.
            ---
            Follow the instructions.
            """);
        var source = new DirectorySkillSource(directory.Path);

        var skill = Assert.Single(await source.GetSkillsAsync(Context(), default));

        Assert.Equal(expected, skill.Description);
    }

    [Theory]
    [InlineData("description: Valid.", "")]
    [InlineData("", "Instructions.")]
    public async Task Import_RejectsMissingRequiredFrontmatterOrInstructions(
        string frontmatter,
        string instructions)
    {
        using var directory = new TemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "SKILL.md"), $$"""
            ---
            name: test_skill
            {{frontmatter}}
            ---
            {{instructions}}
            """);
        var source = new DirectorySkillSource(directory.Path);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await source.GetSkillsAsync(Context(), default));
    }

    [Fact]
    public async Task Import_DoesNotTreatNestedSkillDocumentAsIndependentSkill()
    {
        using var directory = new TemporaryDirectory();
        await WriteSkillAsync(directory.Path, "parent_skill");
        await WriteSkillAsync(Path.Combine(directory.Path, "references", "nested"), "nested_skill");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "skill.json"), """
            { "resources": { "references/nested/SKILL.md": "Reads nested documentation." } }
            """);
        var source = new DirectorySkillSource(directory.Path);

        var skill = Assert.Single(await source.GetSkillsAsync(Context(), default));

        Assert.Equal("parent_skill", skill.Name);
        Assert.Single(skill.Capabilities);
    }

    [Fact]
    public async Task Import_RejectsSymlinkedResourceDirectoryBeforeReadingOutsideFiles()
    {
        using var directory = new TemporaryDirectory();
        using var outside = new TemporaryDirectory();
        await WriteSkillAsync(directory.Path, "safe_skill");
        await File.WriteAllTextAsync(Path.Combine(outside.Path, "secret.md"), "outside secret");
        Directory.CreateSymbolicLink(Path.Combine(directory.Path, "references"), outside.Path);
        var source = new DirectorySkillSource(directory.Path, SkillDirectoryImportMode.Compatibility);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await source.GetSkillsAsync(Context(), default));

        Assert.Contains("Symbolic links are not allowed", exception.Message);
    }

    [Fact]
    public async Task WatchAsync_ReportsNestedResourceChangesForFullReconciliation()
    {
        using var directory = new TemporaryDirectory();
        await WriteSkillAsync(directory.Path, "watched_skill");
        var references = Path.Combine(directory.Path, "references");
        Directory.CreateDirectory(references);
        var resource = Path.Combine(references, "guide.md");
        await File.WriteAllTextAsync(resource, "Version one.");
        var source = new DirectorySkillSource(directory.Path, SkillDirectoryImportMode.Compatibility);
        // Generous, because the notification is delivered on the thread pool, which a busy full run can starve.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var watcher = source.WatchAsync(Context(), timeout.Token).GetAsyncEnumerator();
        var next = watcher.MoveNextAsync().AsTask();

        // Keep changing the resource until the change is reported instead of guessing how long the watcher
        // takes to start: a write that lands before the watch is live is simply not observed, so write again.
        for (var version = 2; !next.IsCompleted; version++)
        {
            await File.WriteAllTextAsync(resource, $"Version {version}.", timeout.Token);
            await Task.WhenAny(next, Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token));
        }

        Assert.True(await next);
        Assert.Equal(SkillSourceChangeKind.Reset, watcher.Current.Kind);
    }

    private static async Task WriteSkillAsync(string path, string name, bool bom = false)
    {
        Directory.CreateDirectory(path);
        var content = $$"""
            ---
            name: {{name}}
            description: Test skill {{name}}.
            ---
            Follow the test instructions.
            """;
        if (bom)
            content = "\uFEFF" + content;
        await File.WriteAllTextAsync(Path.Combine(path, "SKILL.md"), content);
    }

    private static SkillSourceContext Context() => new("agent", "DataTools", null, null);

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hpd-skill-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
