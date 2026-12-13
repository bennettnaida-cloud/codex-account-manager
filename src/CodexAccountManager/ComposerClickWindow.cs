using System.Runtime.InteropServices;

namespace CodexAccountManager;

// A separate no-activate window leaves all non-speed pixels of the strip click-through.
// An alpha of 1 makes the small hit target continuous even between the letters.
internal sealed class ComposerClickWindow(Action click) : NativeWindow, IDisposable
{
    private Rectangle _bounds;
    private bool _pressed;
    internal Rectangle Area => _bounds;

    internal void Show(Rectangle bounds, Bitmap? content = null)
    {
        if (Handle == IntPtr.Zero)
        {
            CreateHandle(new CreateParams
            {
                Caption = content == null ? "Codex · 查看输出速度" : "Codex · 近 15 分钟输出速度",
                Style = unchecked((int)0x80000000),
                ExStyle = 0x08000000 | 0x00080000 | 0x00000080
            });
            if (content == null && !SetLayeredWindowAttributes(Handle, 0, 1, 2))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        if (content != null)
            ComposerStatisticsWindow.DrawLayer(Handle, content, bounds.Location);
        if (!SetWindowPos(Handle, (IntPtr)(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0050))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        _bounds = bounds;
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case 0x21: m.Result = (IntPtr)3; return; // MA_NOACTIVATE
            case 0x20: SetCursor(Cursors.Hand.Handle); m.Result = (IntPtr)1; return;
            case 0x201: _pressed = true; return;
            case 0x202:
                if (_pressed && !_bounds.IsEmpty)
                {
                    _pressed = false;
                    click();
                }
                return;
        }
        base.WndProc(ref m);
    }

    internal void Hide()
    {
        if (!_bounds.IsEmpty && Handle != IntPtr.Zero) ShowWindow(Handle, 0);
        _pressed = false;
        _bounds = Rectangle.Empty;
    }

    internal void TestClick()
    {
        if (Handle == IntPtr.Zero || _bounds.IsEmpty) throw new InvalidOperationException("Missing target");
        SendMessage(Handle, 0x201, (IntPtr)1, IntPtr.Zero);
        SendMessage(Handle, 0x202, IntPtr.Zero, IntPtr.Zero);
    }

    public void Dispose()
    {
        Hide();
        if (Handle != IntPtr.Zero) DestroyHandle();
    }

    [DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int state);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte alpha, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr window, IntPtr after,
        int x, int y, int width, int height, uint flags);
}
