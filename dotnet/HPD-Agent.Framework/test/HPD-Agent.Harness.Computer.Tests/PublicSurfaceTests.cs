namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>
/// What an app can see of the harness, and so what a new version must keep: the harness, its settings, and its functions'
/// requests and results. A type that turns up here by accident is made internal; one that is meant to is added to the list.
/// </summary>
public class PublicSurfaceTests
{
    private static readonly string[] Expected =
    [
        // The harness and its settings
        "ComputerHarnessConfig", "ComputerHostOptions", "ComputerToolHarness", "DesktopAwareness", "OpeningView",
        // Observe
        "ObserveClipboard", "ObserveFind", "ObserveRead", "ObserveRequest", "ObserveResult", "ObserveTable", "ObserveText", "ObserveTree",
        "ObserveWait", "ObserveWindows",
        // Act
        "ActActivate", "ActCancel", "ActCell", "ActCheck", "ActClick", "ActClose", "ActCollapse", "ActConfirm", "ActDecrement", "ActDrag",
        "ActDragEnd", "ActElementStep", "ActExpand", "ActFocus", "ActFreeStep", "ActHover", "ActIncrement", "ActKeys", "ActMaximize",
        "ActMenu", "ActMinimize", "ActNext", "ActOpen", "ActPlace", "ActPoint", "ActPress", "ActQuery", "ActRangeEnd", "ActRequest",
        "ActRestore", "ActResult", "ActScroll", "ActScrollAt", "ActScrollIntoView", "ActSelect", "ActSelectRange", "ActSelectText",
        "ActSetCaret", "ActSetClipboard", "ActSetValue", "ActShowMenu", "ActStep", "ActStepResult", "ActToggle", "ActType", "ActUncheck",
        "ActWait", "ActWindowStep", "ActWindows", "WaitCondition", "WaitElement", "WaitRef", "WaitText", "WaitWindow",
        // Capture
        "CaptureNative", "CaptureOf", "CaptureRequest", "CaptureResult", "CaptureView", "CaptureZoom",
        // What the results are made of
        "ComputerError", "ElementRead", "ElementView", "EvidenceView", "FormatChange", "FormattedParts", "NowView", "OmissionView",
        "RectView", "TableRowView", "TextView", "TreeChanges", "TreeView", "TypingView", "WaitView", "WindowChanges", "WindowView",
        // What HPD's source generators add to every harness
        "ComputerToolHarnessRegistration", "ComputerToolHarness_ActArgs", "ComputerToolHarness_CaptureArgs",
        "ComputerToolHarness_ObserveArgs", "HPD.Agent.Generated.HarnessSettings_HPD_Agent_ToolHarness_Computer_ComputerHarnessConfig",
        "HPD.Agent.Generated.ToolHarnessRegistry",
    ];

    [Fact]
    public void Only_the_harness_its_settings_and_its_contracts_are_public()
    {
        var actual = typeof(ComputerToolHarness).Assembly.GetExportedTypes()
            .Select(t => t.FullName!.Replace("HPD.Agent.ToolHarness.Computer.", "", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var added = actual.Except(Expected).Order(StringComparer.Ordinal).ToList();
        var gone = Expected.Except(actual).Order(StringComparer.Ordinal).ToList();
        Assert.True(added.Count == 0 && gone.Count == 0, $"Public and not listed: {string.Join(", ", added)}. Listed and not public: {string.Join(", ", gone)}.");
    }
}
