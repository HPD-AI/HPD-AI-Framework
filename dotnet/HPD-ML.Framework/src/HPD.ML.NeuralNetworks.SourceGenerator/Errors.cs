using Microsoft.CodeAnalysis;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>Every message the build can give about a network. The README lists them too.</summary>
internal static class Errors
{
    public static readonly DiagnosticDescriptor NotPartial = Error("HPDNN001",
        "Write 'partial class {0}', so that the build can find its layers and save it");
    public static readonly DiagnosticDescriptor BadSetting = Error("HPDNN002",
        "'{0}' cannot be saved, because its parameter '{1}' is of type {2}. Use a number, text or true/false.");
    public static readonly DiagnosticDescriptor SettingElsewhere = Error("HPDNN003",
        "Write the settings of '{0}' after its name, as in 'partial class {0}({1}) : Module', so that they can be saved");
    public static readonly DiagnosticDescriptor NotOrdinary = Error("HPDNN004",
        "'{0}' must be an ordinary class, so that a saved model can create it: not generic, not inside another class and not 'file'");
    public static readonly DiagnosticDescriptor NoForward = Error("HPDNN005",
        "'{0}' needs 'public override Tensor Forward(Tensor x)', or 'public Tensor Forward(Tensor photo, Tensor facts)' to read several columns");

    private const string ChangedId = "HPDNN006", ChangedTitle = "A recorded step does not notice a changed variable";
    public static readonly DiagnosticDescriptor ChangedInStep = Warning(ChangedId, ChangedTitle,
        "'{0}' changes while this step is in use, but the step keeps using its first value, because its code is recorded once. Give it to Run as one more input, and read it inside the step from there.");
    public static readonly DiagnosticDescriptor ChangedInNetwork = Warning(ChangedId, ChangedTitle,
        "'{0}' changes, but '{1}' keeps using its first value, because its code is recorded once. Keep the number in a 'State' field, and change it with Set.");
    public static readonly DiagnosticDescriptor ChangedInOptimizer = Warning(ChangedId, ChangedTitle,
        "'{0}' changes, but '{1}' keeps using its first value, because its code is recorded once. Keep the number in memory[\"{0}\"], or use memory.Count to count updates.");

    public static readonly DiagnosticDescriptor CannotLookInside = Error("HPDNN007",
        "The layers or weights in '{0}' would not be saved, because the build cannot find them inside {1}. Use a field of its own, an array, a List or a Dictionary, and make a class of yours that holds layers a 'partial class ... : Module'.");
    public static readonly DiagnosticDescriptor Static = Error("HPDNN008",
        "'{0}' is static, so all networks would share it and it would not be saved. Remove 'static', or move it to another class if it is not a part of this network.");
    public static readonly DiagnosticDescriptor CreatedWhileComputing = Error("HPDNN009",
        "This {0} is created while the network computes, so its weights would be lost. Create it in a field, as in 'readonly {0} name = new(...);', and use the field here.");
    public static readonly DiagnosticDescriptor TwoMeanings = Error("HPDNN010",
        "'{0}(...)' could be the layer '{1}' or the math function. Write '{1}.Forward(...)' for the layer, or 'Tensor.{0}(...)' for the function.");

    private static DiagnosticDescriptor Error(string id, string text) => new(id, "This network cannot be built", text, "HPD.ML", DiagnosticSeverity.Error, true);
    private static DiagnosticDescriptor Warning(string id, string title, string text) => new(id, title, text, "HPD.ML", DiagnosticSeverity.Warning, true);
}
