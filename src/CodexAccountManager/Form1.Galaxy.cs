using System.Drawing.Drawing2D;

namespace CodexAccountManager;

public partial class Form1
{
    private ThemeMode _appearance;
    private bool IsGalaxy => _appearance == ThemeMode.Galaxy;
    private readonly Label _emptySearchHint = new() { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label _searchKey = new() { Text = "Ctrl K", TextAlign = ContentAlignment.MiddleCenter };

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (IsGalaxy && keyData == (Keys.Control | Keys.K) && _searchBox.CanFocus)
        {
            _searchBox.Focus();
            _searchBox.SelectAll();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void InstallGalaxySearchHint()
    {
        foreach (Label hint in new[] { _emptySearchHint, _searchKey })
        {
            hint.Cursor = Cursors.IBeam;
            hint.Click += (_, _) => _searchBox.Focus();
            _searchShell!.Controls.Add(hint);
            hint.BringToFront();
        }
        _searchBox.GotFocus += (_, _) => UpdateGalaxySearchHint();
        _searchBox.LostFocus += (_, _) => UpdateGalaxySearchHint();
        _searchBox.TextChanged += (_, _) => UpdateGalaxySearchHint();
        _searchShell!.Resize += (_, _) => UpdateGalaxySearchHint();
    }

    private void UpdateGalaxySearchHint()
    {
        if (_searchShell == null || _searchShell.IsDisposed) return;
        var visible = IsGalaxy && !_searchBox.Focused && _searchBox.TextLength == 0;
        _emptySearchHint.Visible = visible;
        var showKey = visible && _searchShell.Width >= ScaleUi(220);
        _searchKey.Visible = showKey;
        if (!visible) return;
        _emptySearchHint.Text = _searchBox.PlaceholderText;
        _emptySearchHint.BackColor = _palette.InputBackColor;
        _emptySearchHint.ForeColor = _palette.MutedTextColor;
        _emptySearchHint.Font = _searchBox.Font;
        _emptySearchHint.SetBounds(ScaleUi(36), ScaleUi(4), Math.Max(1,
            _searchShell.Width - ScaleUi(showKey ? 98 : 48)), Math.Max(1,_searchShell.Height-ScaleUi(8)));
        _searchKey.Font = UiFontCache.Get("Segoe UI", 8.25F);
        _searchKey.BackColor = _palette.InputBackColor;
        _searchKey.ForeColor = _palette.MutedTextColor;
        _searchKey.SetBounds(_searchShell.Width-ScaleUi(61),ScaleUi(5),ScaleUi(52),_searchShell.Height-ScaleUi(10));
    }

    private string GalaxyAccountSummary()
    {
        var total = $"共 {_accounts.Count} 个账号";
        if (_accounts.Count == 0) return "添加账号后，即可启动 Codex 或 CLI";
        return GetCurrentAccountRecord() is { } active
            ? total + "   ·   当前使用 " + active.Name
            : total + "   ·   选择账号启动 Codex 或 CLI";
    }

    private void ApplyWorkspaceLayout()
    {
        if (_sidebarFooter?.Parent is not Panel sidebar ||
            sidebar.Parent is not TableLayoutPanel root) return;

        // Keep a single logical width across themes. Changing the column forces
        // WinForms to reposition every card and can leave a horizontal scrollbar.
        const int railWidth = 144;
        if (root.ColumnStyles[0].Width != ScaleUi(railWidth))
            root.ColumnStyles[0].Width = ScaleUi(railWidth);
        var icon = sidebar.Controls["ManagerIcon"];
        if (icon != null)
        {
            icon.SetBounds(ScaleUi(13), ScaleUi(14), ScaleUi(30), ScaleUi(30));
            icon.Visible = !IsGalaxy;
        }
        _currentVersionLabel.UseCompatibleTextRendering = !IsGalaxy;
        _currentVersionLabel.Text = (IsGalaxy ? "v" : "当前版本\n") + AppUpdateService.DisplayVersion;
        _currentVersionLabel.Font = UiFontCache.Get(IsGalaxy ? "Segoe UI" : Font.FontFamily.Name, IsGalaxy ? 8F : 8.3F);
        var wordmarkLeft = ScaleUi(50);
        _currentVersionLabel.SetBounds(wordmarkLeft, ScaleUi(IsGalaxy ? 33 : 8),
            ScaleUi(railWidth - 8) - wordmarkLeft, ScaleUi(IsGalaxy ? 19 : 44));
        _headerTitle.Font = UiFontCache.Get(Font.FontFamily, IsGalaxy ? 15F : 12.6F, FontStyle.Bold);
        _headerSubtitle.Font = UiFontCache.Get(Font.FontFamily, IsGalaxy ? 9F : 8.4F);
        _headerTitle.UseCompatibleTextRendering = _headerSubtitle.UseCompatibleTextRendering = !IsGalaxy;
        if (_searchShell != null) _searchShell.Radius = IsGalaxy ? ScaleUi(12) : 10;
        _addAccountNavButton.TextAlign = IsGalaxy ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleLeft;
        _addAccountNavButton.CenterGlyphWithText = IsGalaxy;
        _addAccountNavButton.ShowIconTile = !IsGalaxy;
        _addAccountNavButton.Font = UiFontCache.Get(Font.FontFamily, 9.5F, FontStyle.Bold);
        if (IsGalaxy) StyleGalaxyButton(_addAccountNavButton, ModernButtonGlyph.Plus, primary: true);
        else
        {
            foreach (var button in sidebar.Controls.OfType<ModernButton>())
            {
                button.Left = ScaleUi(9);
                button.Width = ScaleUi(railWidth) - 2 * button.Left;
                button.IconWidth = ScaleUi(19);
                button.Radius = 12;
                button.Padding = new Padding(ScaleUi(8), 0, ScaleUi(5), 0);
            }
        }
        UpdateSidebarFooterLayout();
        sidebar.Invalidate();
    }

    private void LayoutGalaxySidebar(Control sidebar, Control footer, Label themeLabel)
    {
        if (sidebar.Width < 2 || sidebar.Height < 2) return;
        var inset = ScaleUi(9);
        var width = Math.Max(1, sidebar.ClientSize.Width - 2 * inset);
        var update = _updateAvailableButton.Visible ? ScaleUi(42) : 0;
        var bottom = sidebar.ClientSize.Height - ScaleUi(14);
        var pickerHeight = ScaleUi(36);
        var footerTop = bottom - pickerHeight - ScaleUi(26) - update;
        footer.SetBounds(inset, footerTop, width, bottom - footerTop);
        _updateAvailableButton.SetBounds(0, 0, width, ScaleUi(36));
        themeLabel.SetBounds(0, update, width, ScaleUi(22));
        _themeModePicker.SetBounds(0, update + ScaleUi(26), width, pickerHeight);

        ModernButton[] items = [_accountSwitchNavButton, _unifiedHistoryNavButton,
            _statusCheckNavButton, _quotaUsageNavButton, _accountRotationNavButton,
            _systemConfigNavButton, _proxyManagementNavButton];
        int top = ScaleUi(65);
        var gap = ScaleUi(5);
        _addAccountNavButton.SetBounds(inset, top, width, ScaleUi(35));
        var spacing = Math.Clamp((footerTop - _addAccountNavButton.Bottom - ScaleUi(39)) / 7,
            ScaleUi(25), ScaleUi(41));
        var showLabels = footerTop >= ScaleUi(525);
        top = _addAccountNavButton.Bottom + ScaleUi(showLabels ? 42 : 16);
        if (showLabels)
            spacing = Math.Min(spacing, (footerTop - top - ScaleUi(50)) / 7);
        for (var i = 0; i < items.Length; i++)
        {
            if (i == 5) top += ScaleUi(showLabels ? 34 : 10);
            var button = items[i];
            button.SetBounds(inset, top, width, spacing - gap);
            button.Padding = new Padding(ScaleUi(8), 0, ScaleUi(5), 0);
            button.IconWidth = ScaleUi(19);
            button.Radius = ScaleUi(8);
            top += spacing;
        }
        sidebar.Invalidate();
    }

    private void DrawGalaxySidebar(Graphics g, Control sidebar)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var mark = new Rectangle(ScaleUi(13), ScaleUi(16), ScaleUi(30), ScaleUi(30));
        GalaxyArtwork.DrawLogo(g, mark);
        static void Label(Graphics g, string text, Font font, Color color, Rectangle rect) =>
            TextRenderer.DrawText(g, text, font, rect, color, TextFormatFlags.Left |
                TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        Label(g, "Codex", UiFontCache.Get("Segoe UI", 12F, FontStyle.Bold), _palette.TextColor,
            new Rectangle(ScaleUi(50), ScaleUi(10), ScaleUi(87), ScaleUi(24)));
        if (_sidebarFooter != null && _sidebarFooter.Top >= ScaleUi(525))
        {
            var font = UiFontCache.Get(Font.FontFamily, 8.2F);
            foreach (var (caption, y) in new[] { ("工作区", _accountSwitchNavButton.Top),
                ("设置", _systemConfigNavButton.Top) })
                Label(g, caption, font, _palette.MutedTextColor,
                    new Rectangle(ScaleUi(17), y - ScaleUi(28), sidebar.Width / 2, ScaleUi(22)));
        }
    }

    private void StyleGalaxyButton(ModernButton button, ModernButtonGlyph glyph,
        bool primary = false, bool quiet = false)
    {
        button.IconGlyph = glyph;
        button.IconWidth = ScaleUi(15);
        button.CenterGlyphWithText = true;
        button.ShowIconTile = button.UseSurfaceSheen = false;
        button.Padding = new Padding(ScaleUi(6), 0, ScaleUi(6), 0);
        button.Radius = ScaleUi(8);
        button.AutoShrinkText = true;
        button.MinimumFontSize = 8F;
        button.Font = UiFontCache.Get(Font.FontFamily, button == _addAccountNavButton ? 9.6F : 8.8F,
            primary ? FontStyle.Bold : FontStyle.Regular);
        button.BaseBackColor = primary ? _palette.PrimaryColor : _palette.SoftButtonColor;
        button.HoverBackColor = primary ? _palette.PrimaryHoverColor : _palette.SoftButtonHoverColor;
        button.PressedBackColor = primary ? _palette.PrimaryPressedColor : _palette.SidebarSelectedColor;
        button.BackColor = button.BaseBackColor;
        button.ForeColor = button.TextColor = primary ? Color.White : quiet ? _palette.AccentColor : _palette.SidebarTextColor;
        button.ShadowColor = Color.Transparent;
        button.GradientBackColor = primary ? Color.FromArgb(142, 156, 96, 247) : Color.Transparent;
        button.BorderColor = primary ? Color.FromArgb(172, 147, 101, 247) :
            quiet ? Color.Transparent : Color.FromArgb(78, 69, 109);
        button.DisabledBackColor = _palette.SurfaceAltColor;
        button.DisabledTextColor = _palette.MutedTextColor;
    }
}
