using Microsoft.Win32;
using VolumeBooster.Core;

namespace VolumeBooster;

internal sealed class MainForm : Form
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "VolumeBooster";

    private readonly BoostSettings _settings;
    private readonly BoostEngine _engine;
    private readonly bool _startHidden;
    private readonly NotifyIcon _tray;
    private readonly Label _outputLabel;
    private readonly ComboBox _sinkCombo;
    private readonly CheckBox _allCheck;
    private readonly TrackBar _allSlider;
    private readonly Label _allValue;
    private readonly FlowLayoutPanel _list;
    private readonly Label _emptyLabel;
    private readonly Label _statusLabel;
    private readonly Dictionary<string, AppRow> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 500 };
    private readonly ToolStripMenuItem _startupItem;
    private List<DeviceInfo> _sinkCandidates = [];
    private bool _updatingControls;
    private bool _exiting;
    private bool _hintShown;

    public MainForm(BoostSettings settings, BoostEngine engine, bool startHidden)
    {
        _settings = settings;
        _engine = engine;
        _startHidden = startHidden;

        Text = "Volume Booster";
        Icon = AppIcon.Create();
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(600, 520);
        MinimumSize = new Size(480, 360);
        Padding = new Padding(12);

        // --- Header: devices -------------------------------------------------------------
        var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _outputLabel = new Label { AutoSize = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font, FontStyle.Bold) };
        header.Controls.Add(new Label { Text = "출력 장치", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        header.Controls.Add(_outputLabel, 1, 0);

        _sinkCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        _sinkCombo.SelectedIndexChanged += (_, _) => OnSinkChanged();
        header.Controls.Add(new Label { Text = "우회 장치", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        header.Controls.Add(_sinkCombo, 1, 1);
        var hint = new Label
        {
            Text = "부스트할 앱의 원래 소리를 보내 두는 장치입니다. 쓰지 않는 장치(Digital Output 등)를 고르세요. 사용 중에는 자동으로 음소거됩니다.",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            MaximumSize = new Size(560, 0),
            Margin = new Padding(3, 2, 3, 8),
        };
        header.Controls.Add(hint, 0, 2);
        header.SetColumnSpan(hint, 2);

        // --- All apps ----------------------------------------------------------------------
        var all = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(0, 4, 0, 4) };
        all.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        all.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        all.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));
        _allCheck = new CheckBox { Text = "모든 앱 부스트", Dock = DockStyle.Fill, Font = new Font(Font, FontStyle.Bold) };
        _allSlider = AppRow.Slider();
        _allValue = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight };
        all.Controls.Add(_allCheck, 0, 0);
        all.Controls.Add(_allSlider, 1, 0);
        all.Controls.Add(_allValue, 2, 0);
        var allHint = new Label { Text = "켜면 개별 부스트를 켜지 않은 모든 앱에 이 값이 적용됩니다.", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(20, 0, 0, 0) };
        all.Controls.Add(allHint, 0, 1);
        all.SetColumnSpan(allHint, 3);
        _allCheck.CheckedChanged += (_, _) => OnAllChanged();
        _allSlider.ValueChanged += (_, _) =>
        {
            _allValue.Text = $"{_allSlider.Value}%";
            OnAllChanged();
        };

        var separator = new Label { Dock = DockStyle.Top, Height = 1, BorderStyle = BorderStyle.Fixed3D, Margin = new Padding(0, 6, 0, 6) };

        // --- App list ----------------------------------------------------------------------
        _list = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(0, 8, 0, 0),
        };
        _list.ClientSizeChanged += (_, _) => ResizeRows();
        _emptyLabel = new Label
        {
            Text = "소리를 낸 적 있는 앱이 여기에 나타납니다.\n앱에서 소리를 한 번 재생해 보세요.",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(3, 12, 3, 3),
        };
        _list.Controls.Add(_emptyLabel);

        _statusLabel = new Label { Dock = DockStyle.Bottom, AutoSize = false, Height = 24, TextAlign = ContentAlignment.MiddleLeft, ForeColor = SystemColors.GrayText };

        Controls.Add(_list);
        Controls.Add(separator);
        Controls.Add(all);
        Controls.Add(header);
        Controls.Add(_statusLabel);

        // --- Tray --------------------------------------------------------------------------
        _startupItem = new ToolStripMenuItem("Windows 시작 시 실행", null, (_, _) => ToggleStartup()) { Checked = IsStartupEnabled() };
        var menu = new ContextMenuStrip();
        menu.Items.Add("열기", null, (_, _) => ShowWindow());
        menu.Items.Add("모든 부스트 끄기", null, (_, _) => TurnEverythingOff());
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("종료", null, (_, _) => ExitApp());
        _tray = new NotifyIcon { Icon = Icon, Text = "Volume Booster", Visible = true, ContextMenuStrip = menu };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowWindow();
        };

        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveSettings();
        };

        _updatingControls = true;
        _allCheck.Checked = settings.BoostAllApps;
        _allSlider.Value = Gain.ClampPercent(settings.AllAppsPercent);
        _allValue.Text = $"{_allSlider.Value}%";
        _updatingControls = false;

        _engine.Updated += snapshot =>
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(() => ShowSnapshot(snapshot));
        };
    }

    protected override void SetVisibleCore(bool value)
    {
        // Started from the Run key: create the handle (so engine updates arrive) but stay in the tray.
        if (_startHidden && !IsHandleCreated)
        {
            CreateHandle();
            value = false;
        }
        base.SetVisibleCore(value);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!_hintShown)
            {
                _hintShown = true;
                _tray.ShowBalloonTip(3000, "Volume Booster", "트레이에서 계속 실행 중입니다. 완전히 끄려면 트레이 아이콘 → 종료.", ToolTipIcon.Info);
            }
            return;
        }

        // Exiting, logging off or shutting down: put every app back before we go.
        _exiting = true;
        SaveSettings();
        _engine.Dispose();
        _tray.Visible = false;
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Dispose();
            _saveTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private void ShowSnapshot(EngineSnapshot snapshot)
    {
        _updatingControls = true;
        try
        {
            _outputLabel.Text = snapshot.Output?.Name ?? "(없음)";
            UpdateSinkCombo(snapshot);
            UpdateRows(snapshot);

            int boosting = snapshot.Apps.Count(a => a.IsBoosting);
            _statusLabel.Text = snapshot.Error ?? (boosting == 0 ? "부스트 중인 앱 없음" : $"부스트 중: {boosting}개 앱");
            _statusLabel.ForeColor = snapshot.Error is null ? SystemColors.GrayText : Color.Firebrick;
            _tray.Text = boosting == 0 ? "Volume Booster" : $"Volume Booster — {boosting}개 앱 부스트 중";
        }
        finally
        {
            _updatingControls = false;
        }
    }

    private void UpdateSinkCombo(EngineSnapshot snapshot)
    {
        var candidates = snapshot.SinkCandidates.ToList();
        string autoText = $"자동 ({snapshot.Sink?.Name ?? "없음"})";
        bool changed = !candidates.SequenceEqual(_sinkCandidates) || _sinkCombo.Items.Count == 0 || _sinkCombo.Items[0] as string != autoText;
        if (!changed || _sinkCombo.DroppedDown) return;

        _sinkCandidates = candidates;
        _sinkCombo.BeginUpdate();
        _sinkCombo.Items.Clear();
        _sinkCombo.Items.Add(autoText);
        foreach (var device in candidates) _sinkCombo.Items.Add(device.Name);
        int selected = _settings.SinkDeviceId is null ? 0 : candidates.FindIndex(d => d.Id == _settings.SinkDeviceId) + 1;
        _sinkCombo.SelectedIndex = Math.Max(selected, 0);
        _sinkCombo.EndUpdate();
    }

    private void UpdateRows(EngineSnapshot snapshot)
    {
        var present = snapshot.Apps.Select(a => a.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in _rows.Keys.Where(k => !present.Contains(k)).ToList())
        {
            _list.Controls.Remove(_rows[gone]);
            _rows[gone].Dispose();
            _rows.Remove(gone);
        }

        foreach (var app in snapshot.Apps)
        {
            if (!_rows.TryGetValue(app.Key, out var row))
            {
                row = new AppRow(app.Key, app.DisplayName);
                row.Changed += OnAppChanged;
                _rows[app.Key] = row;
                _list.Controls.Add(row);
            }

            _settings.Apps.TryGetValue(app.Key, out var own);
            bool enabled = own?.Enabled ?? false;
            int percent = own?.Percent ?? 100;
            var (status, color) = Describe(app, enabled);
            row.Show(app.DisplayName, enabled, percent, status, color);
        }

        // Keep the list in snapshot order (alphabetical).
        for (int i = 0; i < snapshot.Apps.Count; i++) _list.Controls.SetChildIndex(_rows[snapshot.Apps[i].Key], i);
        _emptyLabel.Visible = _rows.Count == 0;
        ResizeRows();
    }

    private (string Text, Color Color) Describe(AppState app, bool ownEnabled)
    {
        string playing = app.IsPlaying ? "재생 중" : "대기 중";
        if (app.Error is not null) return ($"{playing} · 오류: {app.Error}", Color.Firebrick);
        if (app.IsBoosting && app.EffectivePercent is int p)
        {
            string source = ownEnabled ? "" : " (모든 앱 설정)";
            return ($"{playing} · {p}%로 부스트 중{source}", Color.SeaGreen);
        }
        return ($"{playing} · 원래 소리", SystemColors.GrayText);
    }

    private void ResizeRows()
    {
        int width = _list.ClientSize.Width - _list.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth;
        foreach (var row in _rows.Values) row.Width = Math.Max(width, 300);
    }

    private void OnAppChanged(AppRow row, bool enabled, int percent)
    {
        if (_updatingControls) return;
        var app = _settings.GetOrAddApp(row.Key);
        app.Enabled = enabled;
        app.Percent = percent;
        SettingsChanged();
    }

    private void OnAllChanged()
    {
        if (_updatingControls) return;
        _settings.BoostAllApps = _allCheck.Checked;
        _settings.AllAppsPercent = _allSlider.Value;
        SettingsChanged();
    }

    private void OnSinkChanged()
    {
        if (_updatingControls || _sinkCombo.SelectedIndex < 0) return;
        int index = _sinkCombo.SelectedIndex;
        _settings.SinkDeviceId = index == 0 || index > _sinkCandidates.Count ? null : _sinkCandidates[index - 1].Id;
        SettingsChanged();
    }

    private void TurnEverythingOff()
    {
        foreach (var app in _settings.Apps.Values) app.Enabled = false;
        _settings.BoostAllApps = false;
        _updatingControls = true;
        _allCheck.Checked = false;
        _updatingControls = false;
        SettingsChanged();
    }

    private void SettingsChanged()
    {
        _engine.Apply(_settings);
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveSettings()
    {
        try
        {
            SettingsStore.Save(SettingsStore.DefaultPath, _settings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _statusLabel.Text = $"설정 저장 실패: {e.Message}";
        }
    }

    private void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    private static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValueName) is string;
    }

    private void ToggleStartup()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (IsStartupEnabled()) key.DeleteValue(RunValueName, false);
        else key.SetValue(RunValueName, $"\"{Application.ExecutablePath}\" --minimized");
        _startupItem.Checked = IsStartupEnabled();
    }
}

/// <summary>The same multi-resolution artwork used by the executable and Desktop shortcut.</summary>
internal static class AppIcon
{
    public static Icon Create()
    {
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("VolumeBooster.AppIcon.ico")
            ?? throw new InvalidOperationException("Application icon resource is missing.");
        using var icon = new Icon(stream, 32, 32);
        return (Icon)icon.Clone();
    }
}
