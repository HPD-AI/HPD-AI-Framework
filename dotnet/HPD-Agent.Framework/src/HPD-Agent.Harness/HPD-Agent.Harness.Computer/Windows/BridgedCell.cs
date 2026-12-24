using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using Windows.Win32.UI.Accessibility;

namespace HPD.Agent.ToolHarness.Computer.Windows;

/// <summary>
/// What the system's bridge from older interfaces does not carry over of a table's cell: LibreOffice Calc says whether a cell
/// is selected, and what it holds now, only through the IAccessible2 interfaces of its accessible object. The older one has the
/// text the cell had when it was first asked for (live Windows run).
/// </summary>
[SupportedOSPlatform("windows10.0")]
internal static partial class BridgedCell
{
    /// <summary>The app's own process answers; one that hangs must not hold the reader.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);

    /// <summary>Null when the cell does not say.</summary>
    public static bool? Selected(IUIAutomationElement cell) =>
        Ask<ITableCell, bool?>(cell, c => c.IsSelected(out var selected) == 0 ? selected != 0 : null);

    /// <summary>The cell's text now; null when it does not say.</summary>
    public static string? Text(IUIAutomationElement cell) =>
        Ask<IText, string?>(cell, c =>
        {
            const int ToTheEnd = -1; // IA2_TEXT_OFFSET_LENGTH
            if (c.Text(0, ToTheEnd, out var text) < 0) return null;
            try { return text == 0 ? "" : Marshal.PtrToStringBSTR(text); }
            finally { Marshal.FreeBSTR(text); }
        });

    /// <summary>Replaces the cell's text; false when the cell does not take it. The bridge's own SetValue only looks done: the older interface repeats the new text while the sheet keeps the old (live Windows run).</summary>
    public static bool SetText(IUIAutomationElement cell, string value) =>
        Ask<IEditableText, bool>(cell, c =>
        {
            const int ToTheEnd = -1; // IA2_TEXT_OFFSET_LENGTH
            var text = Marshal.StringToBSTR(value);
            try { return c.ReplaceText(0, ToTheEnd, in text) == 0; }
            finally { Marshal.FreeBSTR(text); }
        });

    private static TResult? Ask<TInterface, TResult>(IUIAutomationElement cell, Func<TInterface, TResult> ask) where TInterface : class
    {
        try
        {
            var asked = Task.Run(() =>
            {
                if (cell.GetCurrentPattern(UIA_PATTERN_ID.UIA_LegacyIAccessiblePatternId) is not IUIAutomationLegacyIAccessiblePattern legacy
                    || legacy.GetIAccessible() is not IServices services) return default;
                var service = typeof(IAccessible).GUID;
                var wanted = typeof(TInterface).GUID;
                if (services.QueryService(in service, in wanted, out var own) != 0 || own == 0) return default;
                try { return new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(own, CreateObjectFlags.UniqueInstance) is TInterface c ? ask(c) : default; }
                finally { Marshal.Release(own); }
            });
            return asked.Wait(Limit) ? asked.Result : default;
        }
        catch (AggregateException) { return default; }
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

    /// <summary>IAccessibleText, up to the member asked for, in the order of its declaration.</summary>
    [GeneratedComInterface, Guid("24FD2FFB-3AAD-4A08-8335-A3AD89C0FB4B")]
    internal partial interface IText
    {
        [PreserveSig] int AddSelection(int start, int end);
        [PreserveSig] int Attributes(int offset, out int start, out int end, out nint attributes);
        [PreserveSig] int CaretOffset(out int offset);
        [PreserveSig] int CharacterExtents(int offset, int coordinates, out int x, out int y, out int width, out int height);
        [PreserveSig] int SelectionCount(out int count);
        [PreserveSig] int OffsetAtPoint(int x, int y, int coordinates, out int offset);
        [PreserveSig] int Selection(int index, out int start, out int end);
        [PreserveSig] int Text(int start, int end, out nint text);
    }

    /// <summary>IAccessibleEditableText, up to the member asked for, in the order of its declaration.</summary>
    [GeneratedComInterface, Guid("A59AA09A-7011-4B65-939D-32B1FB5547E3")]
    internal partial interface IEditableText
    {
        [PreserveSig] int CopyText(int start, int end);
        [PreserveSig] int DeleteText(int start, int end);
        [PreserveSig] int InsertText(int offset, in nint text);
        [PreserveSig] int CutText(int start, int end);
        [PreserveSig] int PasteText(int offset);
        [PreserveSig] int ReplaceText(int start, int end, in nint text);
    }
}
