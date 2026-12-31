namespace HPDOS.ToolHarnesses.Middleware;

/// <summary>Provides HTML language intelligence.</summary>
[HpdLanguageServer("html")]
[LanguageServerExtensions(".html", ".htm")]
[LanguageServerLanguageIds(".html", "html", ".htm", "html")]
[LanguageServerRootMarkers("package.json", ".git")]
[LanguageServerExecutable("vscode-html-language-server")]
[LanguageServerArguments("--stdio")]
[LanguageServerSettings("""{"css":{},"html":{},"javascript":{},"js/ts":{"implicitProjectConfig":{}}}""")]
public sealed class HtmlLanguageServer;

/// <summary>Provides CSS-family language intelligence.</summary>
[HpdLanguageServer("css")]
[LanguageServerExtensions(".css", ".scss", ".less")]
[LanguageServerRootMarkers("package.json", ".git")]
[LanguageServerExecutable("vscode-css-language-server")]
[LanguageServerArguments("--stdio")]
[LanguageServerSettings("""{"css":{},"scss":{},"less":{}}""")]
public sealed class CssLanguageServer;

/// <summary>Provides JSON language intelligence.</summary>
[HpdLanguageServer("json")]
[LanguageServerExtensions(".json", ".jsonc")]
[LanguageServerLanguageIds(".json", "json", ".jsonc", "jsonc")]
[LanguageServerRootMarkers("package.json", ".git")]
[LanguageServerExecutable("vscode-json-language-server")]
[LanguageServerArguments("--stdio")]
public sealed class JsonLanguageServer;

/// <summary>Provides YAML language intelligence.</summary>
[HpdLanguageServer("yaml")]
[LanguageServerExtensions(".yaml", ".yml")]
[LanguageServerLanguageIds(".yaml", "yaml", ".yml", "yaml")]
[LanguageServerRootMarkers(".git")]
[LanguageServerExecutable("yaml-language-server")]
[LanguageServerArguments("--stdio")]
public sealed class YamlLanguageServer;

/// <summary>Provides JavaScript and TypeScript diagnostics through ESLint.</summary>
[HpdLanguageServer("eslint")]
[LanguageServerExtensions(".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".vue", ".svelte")]
[LanguageServerLanguageIds(".ts", "typescript", ".tsx", "typescriptreact", ".js", "javascript", ".jsx", "javascriptreact", ".mjs", "javascript", ".cjs", "javascript")]
[LanguageServerRootMarkers(".eslintrc", ".eslintrc.js", ".eslintrc.cjs", ".eslintrc.json", ".eslintrc.yml", ".eslintrc.yaml", "eslint.config.js", "eslint.config.mjs", "eslint.config.cjs", "eslint.config.ts", "eslint.config.mts", "eslint.config.cts")]
[LanguageServerExecutable("vscode-eslint-language-server")]
[LanguageServerArguments("--stdio")]
[LanguageServerSettings("""{"":{"validate":"on","run":"onType","nodePath":null,"workingDirectory":{"mode":"location"},"experimental":{"useFlatConfig":false},"problems":{},"rulesCustomizations":[]}}""")]
public sealed class EslintLanguageServer;

/// <summary>Provides Biome diagnostics through its LSP proxy.</summary>
[HpdLanguageServer("biome")]
[LanguageServerExtensions(".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".json", ".jsonc")]
[LanguageServerLanguageIds(".ts", "typescript", ".tsx", "typescriptreact", ".js", "javascript", ".jsx", "javascriptreact", ".mjs", "javascript", ".cjs", "javascript")]
[LanguageServerRootMarkers("biome.json", "biome.jsonc")]
[LanguageServerExecutable("biome")]
[LanguageServerArguments("lsp-proxy")]
[LanguageServerTraits(LanguageServerTraits.NeedsUnixSockets)]
public sealed class BiomeLanguageServer;

/// <summary>Provides Tailwind CSS language intelligence.</summary>
[HpdLanguageServer("tailwindcss")]
[LanguageServerExtensions(".html", ".css", ".scss", ".js", ".jsx", ".ts", ".tsx", ".vue", ".svelte")]
[LanguageServerLanguageIds(".js", "javascript", ".jsx", "javascriptreact", ".ts", "typescript", ".tsx", "typescriptreact")]
[LanguageServerRootMarkers("tailwind.config.js", "tailwind.config.ts", "tailwind.config.mjs", "tailwind.config.cjs")]
[LanguageServerExecutable("tailwindcss-language-server")]
[LanguageServerArguments("--stdio")]
public sealed class TailwindCssLanguageServer;

/// <summary>Provides Emmet completions for markup and stylesheet files.</summary>
[HpdLanguageServer("emmet-language-server")]
[LanguageServerExtensions(".html", ".css", ".scss", ".less", ".jsx", ".tsx", ".vue", ".svelte")]
[LanguageServerRootMarkers(".git")]
[LanguageServerExecutable("emmet-language-server")]
[LanguageServerArguments("--stdio")]
public sealed class EmmetLanguageServer;

/// <summary>Provides Vue language intelligence.</summary>
[HpdLanguageServer("vue")]
[LanguageServerExtensions(".vue")]
[LanguageServerLanguageIds(".vue", "vue")]
[LanguageServerRootMarkers("vue.config.js", "nuxt.config.js", "nuxt.config.ts", "package.json")]
public sealed partial class VueLanguageServer : ILanguageServerProvider
{
    private static readonly StaticCommandLanguageServerProvider Program = new(["vue.config.js", "nuxt.config.js", "nuxt.config.ts", "package.json"], "typescript-language-server", ["--stdio"]);

    public string ConfigurationIdentity => Program.ConfigurationIdentity;

    public ValueTask<string?> ResolveRootAsync(LanguageServerRootContext context, CancellationToken cancellationToken = default) =>
        Program.ResolveRootAsync(context, cancellationToken);

    public async ValueTask<LanguageServerLaunchDescriptor?> ResolveLaunchAsync(LanguageServerLaunchContext context, CancellationToken cancellationToken = default)
    {
        // Since version 3 Vue's own server leaves the types to a TypeScript server with Vue's plugin.
        if (await context.ToolResolver.FindNodeModuleAsync("typescript/lib/tsserver.js", context.Root, cancellationToken).ConfigureAwait(false) is not { } tsserver ||
            await context.ToolResolver.FindNodeModuleAsync("@vue/typescript-plugin/package.json", context.Root, cancellationToken).ConfigureAwait(false) is not { } plugin)
            return null;
        if (await Program.ResolveLaunchAsync(context, cancellationToken).ConfigureAwait(false) is not { } launch)
            return null;
        return launch with
        {
            InitializationOptions = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["tsserver"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["path"] = tsserver },
                ["plugins"] = new object?[]
                {
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["name"] = "@vue/typescript-plugin",
                        ["location"] = plugin[..^"/node_modules/@vue/typescript-plugin/package.json".Length],
                        ["languages"] = new object?[] { "vue" }
                    }
                }
            }
        };
    }

    public ValueTask<LanguageServerInitialization> CreateInitializationAsync(LanguageServerInitializationContext context, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new LanguageServerInitialization());
}

/// <summary>Provides Svelte language intelligence.</summary>
[HpdLanguageServer("svelte")]
[LanguageServerExtensions(".svelte")]
[LanguageServerLanguageIds(".svelte", "svelte")]
[LanguageServerRootMarkers("svelte.config.js", "svelte.config.mjs", "package.json")]
[LanguageServerExecutable("svelteserver")]
[LanguageServerArguments("--stdio")]
public sealed class SvelteLanguageServer;

/// <summary>Provides Astro language intelligence.</summary>
[HpdLanguageServer("astro")]
[LanguageServerExtensions(".astro")]
[LanguageServerLanguageIds(".astro", "astro")]
[LanguageServerRootMarkers("astro.config.mjs", "astro.config.js", "astro.config.ts")]
public sealed partial class AstroLanguageServer : ILanguageServerProvider
{
    private static readonly StaticCommandLanguageServerProvider Program = new(["astro.config.mjs", "astro.config.js", "astro.config.ts"], "astro-ls", ["--stdio"]);

    public string ConfigurationIdentity => Program.ConfigurationIdentity;

    public ValueTask<string?> ResolveRootAsync(LanguageServerRootContext context, CancellationToken cancellationToken = default) =>
        Program.ResolveRootAsync(context, cancellationToken);

    public async ValueTask<LanguageServerLaunchDescriptor?> ResolveLaunchAsync(LanguageServerLaunchContext context, CancellationToken cancellationToken = default)
    {
        // It has no TypeScript of its own to use, and does not start without being told where the project's is.
        if (await context.ToolResolver.FindNodeModuleAsync("typescript/lib/typescript.js", context.Root, cancellationToken).ConfigureAwait(false) is not { } typescript)
            return null;
        if (await Program.ResolveLaunchAsync(context, cancellationToken).ConfigureAwait(false) is not { } launch)
            return null;
        return launch with
        {
            InitializationOptions = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["typescript"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["tsdk"] = typescript[..^"/typescript.js".Length] }
            }
        };
    }

    public ValueTask<LanguageServerInitialization> CreateInitializationAsync(LanguageServerInitializationContext context, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new LanguageServerInitialization());
}

/// <summary>Provides GraphQL language intelligence.</summary>
[HpdLanguageServer("graphql")]
[LanguageServerExtensions(".graphql", ".gql")]
[LanguageServerLanguageIds(".graphql", "graphql", ".gql", "graphql")]
[LanguageServerRootMarkers(".graphqlrc", ".graphqlrc.json", ".graphqlrc.yml", ".graphqlrc.yaml", "graphql.config.js")]
[LanguageServerExecutable("graphql-lsp")]
[LanguageServerArguments("server", "-m", "stream")]
public sealed class GraphQlLanguageServer;

/// <summary>Provides Prisma schema language intelligence.</summary>
[HpdLanguageServer("prisma")]
[LanguageServerExtensions(".prisma")]
[LanguageServerLanguageIds(".prisma", "prisma")]
[LanguageServerRootMarkers("schema.prisma")]
[LanguageServerExecutable("prisma-language-server")]
[LanguageServerArguments("--stdio")]
[LanguageServerSettings("""{"prisma":{}}""")]
public sealed class PrismaLanguageServer;
