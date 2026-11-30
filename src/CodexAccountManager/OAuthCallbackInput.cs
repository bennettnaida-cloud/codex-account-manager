namespace CodexAccountManager;

internal sealed class OAuthCallbackInput : UserControl
{
    private readonly TextBox _input = new() { Dock = DockStyle.Fill, MaxLength = 16384,
        PlaceholderText = "http://localhost:…/auth/callback?code=…&state=…" };
    private readonly ModernButton _submit = new() { Text = "提交回调", Dock = DockStyle.Fill,
        Margin = new Padding(10, 0, 0, 0), AutoShrinkText = false };
    private readonly Label _status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.TopLeft,
        Padding = new Padding(0, 5, 0, 0), UseCompatibleTextRendering = true, UseMnemonic = false };
    private readonly ModernInputShell _shell;
    private OfficialOAuthCallbackSession? _session;

    internal OAuthCallbackInput(ThemePalette palette)
    {
        AutoScaleMode = AutoScaleMode.Inherit;
        Size = new Size(744, 160);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Margin = Padding.Empty };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 21));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 49));
        var label = new Label { Text = "手动回传授权链接（自动回调未完成时）", Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft };
        ThemeStyler.ApplyLabel(label, palette);
        ThemeStyler.ApplyLabel(_status, palette, true);
        ThemeStyler.ApplyInput(_input, palette);
        _input.Font = UiFontCache.Get("Microsoft YaHei UI", 9.4F);
        _shell = new ModernInputShell(_input) { Dock = DockStyle.Fill, Radius = 11 };
        _shell.ApplyPalette(palette);
        ThemeStyler.ApplyPrimaryButton(_submit, palette);
        layout.Controls.Add(label, 0, 0); layout.SetColumnSpan(label, 2);
        layout.Controls.Add(_shell, 0, 1); layout.Controls.Add(_submit, 1, 1);
        layout.Controls.Add(_status, 0, 2); layout.SetColumnSpan(_status, 2);
        Controls.Add(layout);
        SetSession(null);
        _submit.Click += async (_, _) => await SubmitAsync();
        _input.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            if (_submit.Enabled) await SubmitAsync();
        };
    }

    internal void SetSession(OfficialOAuthCallbackSession? session)
    {
        _session = session;
        _input.Clear();
        _shell.Enabled = _input.Enabled = _submit.Enabled = session != null;
        _status.Text = session == null ? "先生成登录链接，再粘贴完整回调地址。" :
            "粘贴浏览器地址栏的完整回调地址，然后提交。";
    }

    private async Task SubmitAsync()
    {
        var session = _session;
        if (session == null) return;
        var callback = _input.Text;
        _submit.Enabled = _input.Enabled = false;
        _status.Text = "正在提交，请等待官方登录结果…";
        try
        {
            await session.SubmitAsync(callback);
            if (IsDisposed || !ReferenceEquals(_session, session)) return;
            _input.Clear();
            _status.Text = "回调已提交，正在等待官方验证完成…";
        }
        catch (InvalidOperationException ex)
        {
            if (IsDisposed || !ReferenceEquals(_session, session)) return;
            _status.Text = ex.Message;
            _submit.Enabled = _input.Enabled = true;
        }
    }
}
