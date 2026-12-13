using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;

namespace CodexAccountManager;

internal readonly record struct ComposerAnchor(IntPtr Window, Rectangle Bounds, Rectangle Gap)
{
    internal static ComposerAnchor? Locate(IntPtr handle, bool requireForeground = true, ComposerAnchor? previous = null)
    {
        if (handle == IntPtr.Zero || IsIconic(handle) ||
            (requireForeground && GetForegroundWindow() != handle) ||
            !GetWindowRect(handle, out var bounds)) return null;
        GetWindowThreadProcessId(handle, out var pid);
        using var process = Process.GetProcessById((int)pid);
        if (!process.ProcessName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(process.MainModule?.FileName, CodexCliService.ResolveCodexWindowsClientPath(),
                StringComparison.OrdinalIgnoreCase)) return null;
        var frame = Rect(bounds);
        if (frame.Width < 250 || frame.Height < 160) return null;
        var gap = LocateGap(frame, Buttons(handle, previous is { } last && last.Window == handle &&
            last.Bounds == frame ? last.Gap : Rectangle.Empty));
        return gap.IsEmpty ? null : new ComposerAnchor(handle, frame, gap);
    }

    internal bool IsCurrent => Window == GetForegroundWindow() && !IsIconic(Window) &&
        GetWindowRect(Window, out var rect) && Rect(rect) == Bounds;

    internal static Rectangle LocateGap(Rectangle frame, IReadOnlyList<(string Name, Rectangle Box)> buttons)
    {
        // Require two independent controls in one row and keep clear of extra controls
        // such as branch, plan, attachment and dictation buttons.
        foreach (var (name, model) in buttons.OrderByDescending(b => b.Box.Top))
        {
            if (!IsModel(name) || !frame.Contains(model) || model.Height is < 16 or > 180) continue;
            var row = buttons.Where(b => b.Box.Height > 0 && b.Box.Right <= model.Left + 1 &&
                frame.Contains(b.Box) && Math.Abs(b.Box.Top + b.Box.Height / 2 -
                    (model.Top + model.Height / 2)) <= model.Height / 3).ToArray();
            if (!row.Any(b => IsPermissions(b.Name)) && !row.Any(b => IsAdd(b.Name))) continue;
            var left = row.Max(b => b.Box.Right);
            var margin = Math.Max(6, model.Height / 4);
            var width = model.Left - left - margin * 2;
            if (width >= model.Height * 2)
                return new Rectangle(left + margin, model.Top, width, model.Height);
        }
        return Rectangle.Empty;
    }

    private static bool IsModel(string name) =>
        name.Contains("GPT-", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("选择模型", StringComparison.Ordinal) ||
        name.Contains("切换模型", StringComparison.Ordinal) ||
        name.Contains("Select model", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Switch model", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("选择模式", StringComparison.Ordinal) ||
        name.StartsWith("o3", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("o4-", StringComparison.OrdinalIgnoreCase);

    private static bool IsPermissions(string name) =>
        name is "更改权限" or "完全访问" or "默认权限" or "切换权限" ||
        name.Contains("permissions", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Full access", StringComparison.OrdinalIgnoreCase);

    private static bool IsAdd(string name) =>
        name.StartsWith("添加文件", StringComparison.Ordinal) ||
        name.StartsWith("Add files", StringComparison.OrdinalIgnoreCase);

    private static (string Name, Rectangle Box)? ButtonAt(IUIAutomation ui, int x, int y)
    {
        var element = ui.ElementFromPoint(new tagPOINT { x = x, y = y });
        IUIAutomationTreeWalker? walker = null;
        try
        {
            for (var i = 0; element != null && i < 4; i++)
            {
                if (element.CurrentControlType == UIA_ControlTypeIds.UIA_ButtonControlTypeId)
                    return (element.CurrentName ?? "", Rect(element.CurrentBoundingRectangle));
                walker ??= ui.ControlViewWalker;
                var parent = walker.GetParentElement(element);
                Release(element);
                element = parent;
            }
            return null;
        }
        finally
        {
            Release(element);
            Release(walker);
        }
    }

    private static List<(string, Rectangle)> Buttons(IntPtr handle, Rectangle previous)
    {
        IUIAutomation ui = new CUIAutomation8();
        IUIAutomationElement? root = null;
        IUIAutomationCondition? condition = null;
        IUIAutomationCacheRequest? cache = null;
        IUIAutomationElementArray? elements = null;
        try
        {
            if (ui is IUIAutomation2 timed)
            {
                timed.ConnectionTimeout = 500;
                timed.TransactionTimeout = 650;
            }
            if (!previous.IsEmpty)
            {
                // Probe the two edges first. A resize, different composer, or inserted
                // control invalidates this fast path and triggers a fresh layout scan.
                var inset = Math.Max(6, previous.Height / 4) + 4;
                var y = previous.Top + previous.Height / 2;
                if (ButtonAt(ui, previous.Left - inset, y) is { } left && IsPermissions(left.Name) &&
                    ButtonAt(ui, previous.Right + inset, y) is { } right && IsModel(right.Name) &&
                    left.Box.Right + inset - 4 == previous.Left && right.Box.Left - inset + 4 == previous.Right &&
                    right.Box.Top == previous.Top && right.Box.Height == previous.Height)
                    return [left, right];
            }
            root = ui.ElementFromHandle(handle);
            condition = ui.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId,
                UIA_ControlTypeIds.UIA_ButtonControlTypeId);
            cache = ui.CreateCacheRequest();
            cache.AutomationElementMode = AutomationElementMode.AutomationElementMode_None;
            cache.AddProperty(UIA_PropertyIds.UIA_NamePropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_BoundingRectanglePropertyId);
            elements = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, condition, cache);
            var count = elements.Length;
            var result = new List<(string, Rectangle)>();
            for (var i = 0; i < count; i++)
            {
                var button = elements.GetElement(i);
                try
                {
                    var rect = Rect(button.CachedBoundingRectangle);
                    if (rect.Height >= 14 && rect.Width >= 8)
                        result.Add((button.CachedName ?? "", rect));
                }
                finally { Release(button); }
            }
            return result;
        }
        finally
        {
            Release(elements);
            Release(cache);
            Release(condition);
            Release(root);
            Release(ui);
        }
    }

    private static void Release(object? instance)
    {
        if (instance != null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
    }

    private static Rectangle Rect(tagRECT r) => Rectangle.FromLTRB(r.left, r.top, r.right, r.bottom);
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out tagRECT bounds);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
