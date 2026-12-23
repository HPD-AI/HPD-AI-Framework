using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using Windows.Win32.UI.Accessibility;

namespace HPD.Agent.ToolHarness.Computer.Windows;

/// <summary>
/// Whether a table's cell is selected, for one that UI Automation knows no selection of: a LibreOffice Calc cell says it only
/// through the IAccessible2 interface of its accessible object, and in the state of the older one only that the cursor is on it.
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal static partial class TableCellSelection
{
    /// <summary>The app's own process answers this; one that hangs must not hold the reader.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);

    /// <summary>Null when the cell does not say.</summary>
    public static bool? Read(IUIAutomationElement cell)
    {
        try
        {
            var asked = Task.Run(() => Ask(cell));
            return asked.Wait(Limit) ? asked.Result : null;
        }
        catch (AggregateException) { return null; }
    }

    private static bool? Ask(IUIAutomationElement cell)
    {
        if (cell.GetCurrentPattern(UIA_PATTERN_ID.UIA_LegacyIAccessiblePatternId) is not IUIAutomationLegacyIAccessiblePattern legacy
            || legacy.GetIAccessible() is not IServices services) return null;
        var service = typeof(IAccessible).GUID;
        var wanted = typeof(ITableCell).GUID;
        if (services.QueryService(in service, in wanted, out var own) != 0 || own == 0) return null;
        try { return new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(own, CreateObjectFlags.UniqueInstance) is ITableCell c && c.IsSelected(out var selected) == 0 ? selected != 0 : null; }
        finally { Marshal.Release(own); }
    }

    [GeneratedComInterface, Guid("6d5140c1-7436-11ce-8034-00aa006009fa")]
    internal partial interface IServices // IServiceProvider
    {
        [PreserveSig] int QueryService(in Guid service, in Guid wanted, out nint result);
    }

    /// <summary>IAccessibleTableCell, up to the member asked for, in the order of its declaration.</summary>
    [GeneratedComInterface, Guid("594116B1-C99F-4847-AD06-0A7A86ECE645")]
    internal partial interface ITableCell
    {
        [PreserveSig] int ColumnExtent(out int columns);
        [PreserveSig] int ColumnHeaderCells(out nint cells, out int count);
        [PreserveSig] int ColumnIndex(out int column);
        [PreserveSig] int RowExtent(out int rows);
        [PreserveSig] int RowHeaderCells(out nint cells, out int count);
        [PreserveSig] int RowIndex(out int row);
        [PreserveSig] int IsSelected(out byte selected);
    }
}
