namespace VolumeBooster;

/// <summary>One app: on/off, a 0–400% slider and a status line.</summary>
internal sealed class AppRow : TableLayoutPanel
{
    private readonly CheckBox _enabled;
    private readonly TrackBar _slider;
    private readonly Label _value;
    private readonly Label _status;
    private bool _updating;

    public AppRow(string key, string title)
    {
        Key = key;
        ColumnCount = 3;
        RowCount = 2;
        // Fixed height: AutoSize would also override the width the list assigns.
        AutoSize = false;
        Height = 58;
        Margin = new Padding(0, 0, 0, 6);
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));

        _enabled = new CheckBox { Text = title, AutoSize = false, Dock = DockStyle.Fill, AutoEllipsis = true };
        _slider = Slider();
        _value = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight };
        _status = new Label { Dock = DockStyle.Fill, ForeColor = SystemColors.GrayText, AutoEllipsis = true, Margin = new Padding(20, 0, 0, 0) };

        Controls.Add(_enabled, 0, 0);
        Controls.Add(_slider, 1, 0);
        Controls.Add(_value, 2, 0);
        Controls.Add(_status, 0, 1);
        SetColumnSpan(_status, 3);

        _enabled.CheckedChanged += (_, _) =>
        {
            if (!_updating) Changed?.Invoke(this, _enabled.Checked, _slider.Value);
        };
        _slider.ValueChanged += (_, _) =>
        {
            _value.Text = $"{_slider.Value}%";
            if (_updating) return;
            // Moving the slider means "boost this app".
            _updating = true;
            _enabled.Checked = true;
            _updating = false;
            Changed?.Invoke(this, true, _slider.Value);
        };
    }

    public string Key { get; }

    /// <summary>(row, enabled, percent)</summary>
    public event Action<AppRow, bool, int>? Changed;

    public bool IsDragging => _slider.Capture;

    public void Show(string title, bool enabled, int percent, string status, Color statusColor)
    {
        _updating = true;
        _enabled.Text = title;
        _enabled.Checked = enabled;
        if (!IsDragging) _slider.Value = Math.Clamp(percent, _slider.Minimum, _slider.Maximum);
        _value.Text = $"{_slider.Value}%";
        _status.Text = status;
        _status.ForeColor = statusColor;
        _updating = false;
    }

    internal static TrackBar Slider() => new()
    {
        Minimum = Core.Gain.MinPercent,
        Maximum = Core.Gain.MaxPercent,
        TickFrequency = 50,
        SmallChange = 5,
        LargeChange = 25,
        Dock = DockStyle.Fill,
        AutoSize = false,
        Height = 32,
        Value = 100,
    };
}
