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
        "'{0}' needs 'protected override Tensor Compute(Tensor x)', or 'private Tensor Compute(Tensor photo, Tensor facts)' to read several columns");

    public static readonly DiagnosticDescriptor ChangedInLoop = new("HPDNN006", "A recorded step does not notice a changed variable",
        "'{0}' changes in the loop, but the step keeps using its first value, because its code is recorded once. Give it to Run as one more input, and read it inside the step from there.",
        "HPD.ML", DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor CannotLookInside = Error("HPDNN007",
        "The layers or weights in '{0}' would not be saved, because the build cannot find them inside {1}. Use a field of its own, an array, a List or a Dictionary, and make a class of yours that holds layers a 'partial class ... : Module'.");
    public static readonly DiagnosticDescriptor Static = Error("HPDNN008",
        "'{0}' is static, so all networks would share it and it would not be saved. Remove 'static', or move it to another class if it is not a part of this network.");
    public static readonly DiagnosticDescriptor CreatedWhileComputing = Error("HPDNN009",
        "This {0} is created while the network computes, so its weights would be lost. Create it in a field, as in 'readonly {0} name = new(...);', and use the field here.");
    public static readonly DiagnosticDescriptor TwoMeanings = Error("HPDNN010",
        "'{0}(...)' could be the layer '{1}' or the math function. Write '{1}.Forward(...)' for the layer, or 'Tensor.{0}(...)' for the function.");
    public static readonly DiagnosticDescriptor NotKept = Error("HPDNN011",
        "'{0}' can get another value after the network is created. A loaded model would not have it, and would answer differently. Make it 'readonly' or remove its 'set' or 'init', and let a number, text or true/false after the class name decide, as in 'partial class {1}(int size) : Module'.");

    public static readonly DiagnosticDescriptor TwoEngines = Error("HPDNN012",
        "HPD-ML-NeuralNetworks-Pjrt and HPD-ML-NeuralNetworks-Mlx each bring an engine, and a program runs on one. Remove one of them.");

    public static readonly DiagnosticDescriptor BadShape = Operation("HPDNN013", "The shape \"{0}\" {1}");
    public static readonly DiagnosticDescriptor BadMethod = Operation("HPDNN014",
        "Write '{0}' as 'static partial Tensor {0}(...)' with one Tensor for each input of its shape, in a partial class that is not generic");
    public static readonly DiagnosticDescriptor BadCpu = Operation("HPDNN015", "'{0}' needs 'static void {0}Cpu({1})'{2}");
    public static readonly DiagnosticDescriptor BadGradient = Operation("HPDNN016",
        "'{0}' needs 'static {1} {0}Gradient({2})', or [Operation(..., NoGradient = true)] if it has no gradient");

    public static readonly DiagnosticDescriptor BadGpuCode = Operation("HPDNN017", "The GPU code of '{0}' cannot be used: {1}");

    public static readonly DiagnosticDescriptor CannotTranslate = Operation("HPDNN018", "'{0}' cannot be translated for a GPU: {1}");

    public static readonly DiagnosticDescriptor ComputeCalled = Error("HPDNN019",
        "'Compute' of '{0}' is called here directly, so what it computes would not belong to a call of that layer. Call 'Forward' instead.");
    public static readonly DiagnosticDescriptor OwnForward = Error("HPDNN020",
        "'{0}' declares a 'Forward' of its own, which would skip the call of the module. Name it 'Compute': the build writes the 'Forward' that calls it.");

    public static readonly DiagnosticDescriptor OptimizerNotPartial = Optimizer("HPDNN021",
        "Write 'partial class {0}', and not 'file', so that the build can record its settings");
    public static readonly DiagnosticDescriptor OptimizerBadSetting = Optimizer("HPDNN022",
        "The settings of '{0}' cannot be recorded, because its parameter '{1}' is of type {2}. Use a number, text, true/false, an enum, a Rate or an Optimizer.");
    public static readonly DiagnosticDescriptor OptimizerSettingElsewhere = Optimizer("HPDNN023",
        "Write the settings of '{0}' after its name, as in 'partial class {0}({1}) : Optimizer', so that they are recorded");

    private static DiagnosticDescriptor Optimizer(string id, string text) => new(id, "This optimizer cannot be built", text, "HPD.ML", DiagnosticSeverity.Error, true);

    private static DiagnosticDescriptor Operation(string id, string text) => new(id, "This operation cannot be built", text, "HPD.ML", DiagnosticSeverity.Error, true);

    private static DiagnosticDescriptor Error(string id, string text) => new(id, "This network cannot be built", text, "HPD.ML", DiagnosticSeverity.Error, true);
}
