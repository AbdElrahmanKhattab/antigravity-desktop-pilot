using System.Windows;
using System.Windows.Automation;

namespace DesktopPilot.App.Native;

public static class NativeUiaHelper
{
    public static (string Name, string ControlType)? TryGetElementAtPoint(int x, int y)
    {
        try
        {
            var el = AutomationElement.FromPoint(new System.Windows.Point(x, y));
            if (el is null) return null;
            if (el.Current.ProcessId == Environment.ProcessId) return null;

            string name = el.Current.Name ?? "";
            string controlType = el.Current.ControlType?.ProgrammaticName ?? "";
            if (controlType.StartsWith("ControlType.", StringComparison.OrdinalIgnoreCase))
                controlType = controlType["ControlType.".Length..];

            return (name, controlType);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Ensures keyboard focus is inside the target window's Document/Pane control
    /// (for browser canvas games like 2048) without moving the user's real hardware mouse.
    /// </summary>
    public static bool TryEnsureDocumentFocus(long targetHwnd)
    {
        if (targetHwnd <= 0) return false;
        try
        {
            var root = AutomationElement.FromHandle(new IntPtr(targetHwnd));
            if (root is null) return false;

            var focused = AutomationElement.FocusedElement;
            if (focused is not null &&
                focused.Current.ControlType == ControlType.Document &&
                IsDescendantOrSelf(focused, root))
            {
                return true;
            }

            var doc = root.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));

            if (doc is not null && doc.Current.IsKeyboardFocusable)
            {
                doc.SetFocus();
                return true;
            }
        }
        catch
        {
            // Best-effort focus helper; never throw on protected/transient windows.
        }
        return false;
    }

    private static bool IsDescendantOrSelf(AutomationElement element, AutomationElement ancestor)
    {
        try
        {
            var walker = TreeWalker.ControlViewWalker;
            var current = element;
            int depth = 0;
            while (current is not null && depth++ < 32)
            {
                if (Automation.Compare(current, ancestor)) return true;
                current = walker.GetParent(current);
            }
        }
        catch
        {
        }
        return false;
    }
}
