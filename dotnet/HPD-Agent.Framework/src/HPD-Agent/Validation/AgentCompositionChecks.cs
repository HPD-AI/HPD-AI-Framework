using System.Text.Json;
using HPD.Agent.Providers;
using HPD.Environment.Contracts;

namespace HPD.Agent.Validation;

/// <summary>
/// Checks a definition against a runtime's composition: the providers its clients name, the harnesses and functions it
/// references, and the middleware it declares. Each error starts with its <see cref="AgentCompositionErrorCodes"/>
/// code and names the definition path and, where one exists, the closest valid name.
/// </summary>
internal static class AgentCompositionChecks
{
    private static readonly ProviderClientFamily[] Families = Enum.GetValues<ProviderClientFamily>();

    internal static void Check(AgentConfig config, AgentRuntimeComposition composition, List<string> errors)
    {
        CheckProviders(config, composition, errors);
        CheckHarnesses(config, composition, errors);
        CheckMiddleware(config, composition, errors);
        CheckEnvironment(config, config.Environment ?? new EnvironmentSettings(), composition, errors);
    }

    private static void CheckProviders(AgentConfig config, AgentRuntimeComposition composition, List<string> errors)
    {
        if (config.Clients is not { } clients)
            return;
        foreach (var family in Families)
        {
            if (clients.GetFamilyConfig(family) is not { Provider.Key: { Length: > 0 } key } familyConfig)
                continue;
            // A process-local client replaces the provider client for the family; the provider is never resolved.
            if (AgentConfigCopies.HasClientOverride(familyConfig))
                continue;
            var path = $"clients.{family}.provider.key";
            if (!composition.TryGetProvider(key, out var provider))
            {
                var closest = Closest(key, composition.Providers.Select(static candidate =>
                    (candidate.Key, (IEnumerable<string>)[candidate.Key, candidate.DisplayName, .. candidate.Aliases])));
                errors.Add($"{AgentCompositionErrorCodes.ProviderUnknown}: '{path}' names provider '{key}', which the runtime's composition does not have" +
                    (closest is null
                        ? composition.Providers.Count == 0
                            ? "; the runtime has no providers. Reference a provider package."
                            : "."
                        : $". Did you mean '{closest}'?"));
                continue;
            }
            if (provider.Families.Contains(family))
                continue;
            var supporting = composition.Providers
                .Where(candidate => candidate.Families.Contains(family))
                .Select(static candidate => candidate.Key)
                .ToArray();
            var suggestion = Closest(key, supporting.Select(static candidate => (candidate, (IEnumerable<string>)[candidate])))
                ?? (supporting.Length == 1 ? supporting[0] : null);
            errors.Add($"{AgentCompositionErrorCodes.ProviderFamilyUnsupported}: '{path}' names provider '{provider.Key}', which does not implement the {family} family" +
                (suggestion is not null
                    ? $". Did you mean '{suggestion}'?"
                    : supporting.Length == 0
                        ? "; no provider of the runtime's composition implements it."
                        : $". Providers that implement it: {string.Join(", ", supporting.Take(8).Select(static key => $"'{key}'"))}."));
        }
    }

    private static void CheckHarnesses(AgentConfig config, AgentRuntimeComposition composition, List<string> errors)
    {
        var harnesses = composition.Components.Harnesses;
        for (var index = 0; index < config.ToolHarnesses.Count; index++)
        {
            var reference = config.ToolHarnesses[index];
            var path = $"toolHarnesses[{index}]";
            if (string.IsNullOrWhiteSpace(reference.Name))
            {
                errors.Add($"{AgentCompositionErrorCodes.HarnessUnknown}: '{path}.name' is empty; name a harness by its exact activation identity.");
                continue;
            }
            if (!harnesses.TryGetValue(reference.Name, out var factory))
            {
                var closest = Closest(reference.Name, harnesses.Values.Select(static candidate =>
                    (candidate.ActivationIdentity, (IEnumerable<string>)[candidate.ActivationIdentity, candidate.Name])));
                errors.Add($"{AgentCompositionErrorCodes.HarnessUnknown}: '{path}.name' names harness '{reference.Name}', which is not the exact activation identity of a harness of the runtime's composition" +
                    (closest is null ? "." : $". Did you mean '{closest}'?"));
                continue;
            }
            if (reference.Functions is not { } functions)
                continue;
            for (var functionIndex = 0; functionIndex < functions.Count; functionIndex++)
            {
                var name = functions[functionIndex];
                if (!string.IsNullOrWhiteSpace(name) && Declares(factory, name))
                    continue;
                var closest = string.IsNullOrWhiteSpace(name)
                    ? null
                    : Closest(name, DeclaredNames(factory).Select(static candidate => (candidate, (IEnumerable<string>)[candidate])));
                errors.Add($"{AgentCompositionErrorCodes.HarnessFunctionUnknown}: '{path}.functions[{functionIndex}]' names '{name}', which harness '{factory.ActivationIdentity}' does not declare" +
                    (closest is null ? "." : $". Did you mean '{closest}'?"));
            }
        }
    }

    internal static void CheckEnvironment(AgentConfig config, EnvironmentSettings settings, AgentRuntimeComposition composition, List<string> errors)
    {
        var environment = settings.Name ?? EnvironmentPartNames.Default;
        if (!composition.Environments.TryGetValue(environment, out var offered))
        {
            if (settings.Name is not null)
            {
                errors.Add($"{EnvironmentErrorCodes.PartMissing}: 'environment.name': {RuntimeEnvironments.MissingText(environment, composition.Environments.Keys)}");
                return;
            }

            var none = composition.Environments.Count == 0
                ? "the runtime has no environment. Add one with WithEnvironment"
                : $"the runtime has no default environment. Name one of its others in 'environment.name': {string.Join(", ", composition.Environments.Keys.Order(StringComparer.Ordinal))}";
            if (settings.AsksForSomething())
                errors.Add($"{EnvironmentErrorCodes.FeatureMissing}: 'environment' asks for something, but {none}.");
            foreach (var reference in config.ToolHarnesses ?? [])
            {
                if (!string.IsNullOrWhiteSpace(reference.Name) && composition.Components.Harnesses.TryGetValue(reference.Name, out var needing))
                    errors.AddRange(needing.RequiredEnvironmentFeatures.Select(feature =>
                        $"{EnvironmentErrorCodes.FeatureMissing}: harness '{needing.Name}' needs '{feature}', but {none}."));
            }

            return;
        }

        var place = settings.Name is null ? "the runtime's environment" : $"environment '{environment}'";
        // What a harness needs and nobody mentioned is given; the rest is checked as if the definition said so.
        var written = settings;
        settings = EnvironmentSettings.WithNeeds(settings, HarnessesOf(config, composition).SelectMany(static harness => harness.RequiredEnvironmentFeatures),
            composition.DeclaredBy(environment));
        if (settings.Sandbox is { } sandbox)
            CheckPart("environment.sandbox", "sandbox", sandbox, EnvironmentFeatureIds.Commands);
        if (settings.Desktop?.Name is { } desktop &&
            CheckPart("environment.desktop", "desktop", desktop, EnvironmentFeatureIds.Desktop) is { } screen)
            CheckLimitsReach(desktop, screen);
        foreach (var service in settings.Services ?? [])
            CheckPart("environment.services", "service", service, EnvironmentFeatureIds.Services);
        if (settings.Commands == true && !offered.Has(EnvironmentFeatureIds.Commands))
            Missing("environment.commands", "commands");

        var filesRefused = settings.Files is { GrantsNothing: true };
        if (filesRefused && settings.Commands == true)
            errors.Add($"{EnvironmentErrorCodes.SettingsInvalid}: 'environment' has commands but no files, and a command can read files.");
        if (settings.Files is { GrantsNothing: false } files)
        {
            if (!offered.Has(EnvironmentFeatureIds.Files))
                Missing("environment.files", "files");
            else
            {
                foreach (var (name, access) in files.Folders)
                {
                    if (CheckPart("environment.files", "folder", name, EnvironmentFeatureIds.Files) is { } folder && access == FolderAccess.ReadWrite &&
                        folder.Facts.GetValueOrDefault(EnvironmentFeatureFacts.Access) == "readOnly")
                        errors.Add($"{EnvironmentErrorCodes.FeatureMissing}: 'environment.files' asks to write to folder '{name}', which is read-only in {place}.");
                }
            }
        }

        foreach (var reference in config.ToolHarnesses ?? [])
        {
            if (string.IsNullOrWhiteSpace(reference.Name) || !composition.Components.Harnesses.TryGetValue(reference.Name, out var harness))
                continue;
            foreach (var feature in harness.RequiredEnvironmentFeatures)
            {
                if (!offered.Has(feature))
                    errors.Add($"{EnvironmentErrorCodes.FeatureMissing}: harness '{harness.Name}' needs '{feature}', which {place} does not offer.");
                else if (!settings.Grants(feature, offered))
                    errors.Add($"{EnvironmentErrorCodes.SettingsInvalid}: harness '{harness.Name}' needs '{feature}', {NotGiven(feature)}");
            }
            foreach (var conflict in ConflictsOf(reference, harness))
                errors.Add($"{EnvironmentErrorCodes.SettingsInvalid}: {conflict}");
        }

        IEnumerable<string> ConflictsOf(ToolHarnessReference reference, ToolHarnessFactory harness)
        {
            if (reference.Config is not { } json || harness.Configuration is not { } contract || !contract.ConfigurationType.IsAssignableTo(typeof(IChecksEnvironment)))
                return [];
            try { return ((IChecksEnvironment)contract.Decode(json)).FindConflicts(settings, offered).ToArray(); }
            // Settings that cannot be read are reported where the harness is composed.
            catch (Exception error) when (error is AgentRunConfigurationException or JsonException or FormatException or OverflowException
                or InvalidOperationException or KeyNotFoundException)
            {
                return [];
            }
        }

        // Either the definition says otherwise, or nobody can know which one is meant.
        string NotGiven(string feature)
        {
            var (path, mentioned) = feature == EnvironmentFeatureIds.Desktop ? ("environment.desktop", written.Desktop is not null)
                : EnvironmentSettings.IsService(feature) ? ("environment.services", written.Services is not null)
                : ("environment", true);
            if (path == "environment")
                return "which 'environment' does not give the agent.";
            var names = string.Join(", ", offered[feature]!.Parts.Select(static part => part.Name));
            return mentioned
                ? $"which '{path}' does not give the agent. Leave '{path}' out, or name the one it uses: {names}."
                : $"and {place} has {names}. Name the one it uses in '{path}'.";
        }

        // An agent can use everything on its desktop, so a limit of its own means nothing where the desktop has more.
        void CheckLimitsReach(string name, EnvironmentFeaturePart screen)
        {
            foreach (var folder in (screen.Facts.GetValueOrDefault(EnvironmentFeatureFacts.Folders) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var readOnly = offered[EnvironmentFeatureIds.Files]?.Parts.FirstOrDefault(part => part.Name == folder)?
                    .Facts.GetValueOrDefault(EnvironmentFeatureFacts.Access) == "readOnly";
                var most = readOnly ? FolderAccess.ReadOnly : FolderAccess.ReadWrite;
                if (settings.Files is { } limit && (limit.Every ?? limit.Folders.GetValueOrDefault(folder)) < most)
                    errors.Add($"{EnvironmentErrorCodes.LimitNotEnforceable}: 'environment.files' limits folder '{folder}', but desktop '{name}' has more access to it, and the agent can use everything on its desktop.");
            }
            if (settings.Internet == AgentInternetAccess.Blocked && screen.Facts.GetValueOrDefault(EnvironmentFeatureFacts.Internet) is { } internet && internet != "none")
                errors.Add($"{EnvironmentErrorCodes.LimitNotEnforceable}: 'environment.internet' is blocked, but desktop '{name}' has internet access, and the agent can use everything on its desktop.");
        }

        void Missing(string path, string feature) =>
            errors.Add($"{EnvironmentErrorCodes.FeatureMissing}: '{path}' asks for {feature}, which {place} does not offer.");

        EnvironmentFeaturePart? CheckPart(string path, string kind, string name, string feature)
        {
            if (offered[feature] is not { } found)
            {
                Missing(path, feature);
                return null;
            }

            var part = found.Parts.FirstOrDefault(candidate => candidate.Name == name);
            if (part is null && (name != EnvironmentPartNames.Default || found.Parts.Count > 0))
                errors.Add($"{EnvironmentErrorCodes.PartMissing}: '{path}' names {kind} '{name}', which {place} does not have. It has {(found.Parts.Count == 0 ? "none" : string.Join(", ", found.Parts.Select(static candidate => candidate.Name)))}.");
            return part;
        }
    }

    private static IEnumerable<ToolHarnessFactory> HarnessesOf(AgentConfig config, AgentRuntimeComposition composition)
    {
        foreach (var reference in config.ToolHarnesses ?? [])
            if (!string.IsNullOrWhiteSpace(reference.Name) && composition.Components.Harnesses.TryGetValue(reference.Name, out var harness))
                yield return harness;
    }

    private static void CheckMiddleware(AgentConfig config, AgentRuntimeComposition composition, List<string> errors)
    {
        var middlewares = composition.Components.Middlewares;
        for (var index = 0; index < (config.Middlewares?.Count ?? 0); index++)
        {
            var name = config.Middlewares![index].Name;
            if (!string.IsNullOrWhiteSpace(name) && middlewares.ContainsKey(name))
                continue;
            var path = $"middlewares[{index}].name";
            var closest = string.IsNullOrWhiteSpace(name)
                ? null
                : Closest(name, middlewares.Values.Select(static candidate =>
                    (candidate.Name, (IEnumerable<string>)[candidate.Name, candidate.MiddlewareType.Name])));
            errors.Add($"{AgentCompositionErrorCodes.MiddlewareUnknown}: '{path}' names middleware '{name}', which the runtime's composition does not have" +
                (closest is null ? "." : $". Did you mean '{closest}'?"));
        }
    }

    /// <summary>
    /// Whether <paramref name="name"/> selects something the harness declares, as the agent build reads a function
    /// selection: a function (bare or qualified, ignoring case), a declaration member (function, skill, subagent, or
    /// workflow), or a capability source and the tools under it (<c>source</c>, <c>source.tool</c>, <c>source:tool</c>).
    /// </summary>
    private static bool Declares(ToolHarnessFactory factory, string name)
    {
        var bare = ContainerFunctionProjection.Unqualify(name);
        if ((factory.FunctionNames ?? []).Contains(bare, StringComparer.OrdinalIgnoreCase) ||
            (factory.FunctionDeclarations ?? []).Any(declaration =>
                string.Equals(declaration.FunctionName, bare, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(declaration.DeclarationMemberName, name, StringComparison.Ordinal)))
            return true;
        if (MemberNames(factory).Contains(name, StringComparer.Ordinal))
            return true;
        return SourceNames(factory).Any(source =>
            string.Equals(name, source, StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(source + ".", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(source + ":", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> MemberNames(ToolHarnessFactory factory) =>
        (factory.SkillDeclarationNames ?? [])
            .Concat(factory.SubAgentDeclarationNames ?? [])
            .Concat(factory.WorkflowDeclarationNames ?? []);

    private static IEnumerable<string> SourceNames(ToolHarnessFactory factory) =>
        (factory.SourceNames ?? [])
            .Concat(factory.McpSourceNames ?? [])
            .Concat(factory.OpenApiSourceNames ?? []);

    private static IEnumerable<string> DeclaredNames(ToolHarnessFactory factory) =>
        (factory.FunctionNames ?? [])
            .Concat((factory.FunctionDeclarations ?? []).Select(static declaration => declaration.FunctionName))
            .Concat(MemberNames(factory))
            .Concat(SourceNames(factory))
            .Distinct(StringComparer.Ordinal);

    /// <summary>
    /// Returns the candidate closest to <paramref name="value"/>: one with a form equal to it ignoring case (for
    /// example a harness's short name), otherwise the one with the smallest edit distance to any of its forms, within a
    /// third of the value's length.
    /// </summary>
    internal static string? Closest(string value, IEnumerable<(string Suggestion, IEnumerable<string> Forms)> candidates)
    {
        string? best = null;
        var bestDistance = int.MaxValue;
        var limit = Math.Max(2, value.Length / 3);
        foreach (var (suggestion, forms) in candidates)
        {
            foreach (var form in forms)
            {
                if (string.IsNullOrEmpty(form))
                    continue;
                var distance = string.Equals(form, value, StringComparison.OrdinalIgnoreCase)
                    ? 0
                    : Distance(value.ToLowerInvariant(), form.ToLowerInvariant(), limit);
                if (distance < bestDistance ||
                    (distance == bestDistance && best is not null && string.CompareOrdinal(suggestion, best) < 0))
                {
                    best = suggestion;
                    bestDistance = distance;
                }
            }
        }
        return bestDistance <= limit ? best : null;
    }

    /// <summary>The Levenshtein distance between two strings, or a value above <paramref name="limit"/> once it exceeds it.</summary>
    private static int Distance(string left, string right, int limit)
    {
        if (Math.Abs(left.Length - right.Length) > limit)
            return limit + 1;
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++)
            previous[j] = j;
        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            var rowMinimum = current[0];
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                rowMinimum = Math.Min(rowMinimum, current[j]);
            }
            if (rowMinimum > limit)
                return limit + 1;
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }
}
