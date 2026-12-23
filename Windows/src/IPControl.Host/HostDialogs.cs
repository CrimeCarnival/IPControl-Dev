using IPControl.Shared;

namespace IPControl.Host;

internal class HostDialog : Form
{
    protected readonly CommandButton Confirm;
    protected readonly CommandButton Cancel;
    protected int Px(int size) => AppTheme.Scale(this, size);

    protected HostDialog(string title, int height, string confirm = "保存", int width = 448)
    {
        Text = title;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        Font = AppTheme.Body;
        AutoScaleMode = AutoScaleMode.None;
        AutoScroll = true;
        ClientSize = new Size(Px(width), Math.Min(Px(height), Screen.FromPoint(Cursor.Position).WorkingArea.Height - Px(54)));
        Confirm = new CommandButton(confirm, primary: true) { DialogResult = DialogResult.OK, TabIndex = 90 };
        Cancel = new CommandButton("取消") { DialogResult = DialogResult.Cancel, TabIndex = 91 };
        Place(Confirm, width - 218, height - 58, 94, 35);
        Place(Cancel, width - 116, height - 58, 94, 35);
        AcceptButton = Confirm;
        CancelButton = Cancel;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        AppTheme.Apply(this);
    }

    protected T Place<T>(T control, int left, int top, int width, int height) where T : Control
    {
        control.SetBounds(Px(left), Px(top), Px(width), Px(height));
        if (control != Confirm && control != Cancel) control.TabIndex = Controls.Count;
        Controls.Add(control);
        return control;
    }

    protected Label Caption(string text, int left, int top, int width, bool heading = false, int height = 30) =>
        Place(new Label
        {
            Text = text, UseMnemonic = false, AutoEllipsis = true, Font = heading ? AppTheme.Strong : AppTheme.Body,
            TextAlign = ContentAlignment.MiddleLeft, Tag = heading ? "" : "muted"
        }, left, top, width, height);

    protected NumericUpDown Number(string name, int value, int max, int left, int top, int width = 130, int min = 1) =>
        Place(new NumericUpDown { AccessibleName = name, Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max) },
            left, top, width, 32);

    protected CheckBox Toggle(string text, bool value, int top) =>
        Place(new CheckBox { Text = text, Checked = value }, 24, top, 394, 32);
}

internal sealed class AddressDialog : HostDialog
{
    private readonly TextBox _host;
    private readonly NumericUpDown _port;
    public string Host => _host.Text.Trim();
    public int Port => (int)_port.Value;

    public AddressDialog(string host, int port) : base("手动添加设备", 177, "添加并连接")
    {
        Caption("IP 地址或主机名", 24, 20, 250);
        Caption("端口", 310, 20, 110);
        _host = Place(new TextBox { Text = host, AccessibleName = "IP 地址或主机名" }, 24, 56, 270, 32);
        _port = Number("端口", port, 65535, 310, 56, 110);
        _host.TextChanged += (_, _) => Confirm.Enabled = Host.Length > 0;
        Confirm.Enabled = Host.Length > 0;
    }
}

internal sealed class PairDialog : HostDialog
{
    public PairDialog(string name, string challenge, string? fingerprint) : base("配对确认", fingerprint == null ? 214 : 298, "配对")
    {
        Caption($"请核对 {name} 上的配对码", 24, 18, 400, true);
        var code = Caption(challenge, 24, 58, 400, true, 65);
        code.TextAlign = ContentAlignment.MiddleCenter;
        code.Font = AppTheme.Title;
        if (fingerprint != null) Caption($"TLS 指纹   {fingerprint}", 24, 128, 400, false, 84);
    }
}

internal sealed class DiscoveryDialog : HostDialog
{
    private readonly ListBox _list;
    private readonly IReadOnlyList<DiscoveryService.AgentInfo> _agents;
    public DiscoveryService.AgentInfo? Selected => _list.SelectedIndex >= 0 ? _agents[_list.SelectedIndex] : null;

    public DiscoveryDialog(IReadOnlyList<DiscoveryService.AgentInfo> agents) : base("局域网设备", 302, "连接", 530)
    {
        _agents = agents;
        Caption($"发现 {agents.Count} 台设备", 22, 14, 450, true);
        _list = Place(new ListBox { AccessibleName = "发现的设备", HorizontalScrollbar = true }, 22, 52, 486, 176);
        foreach (var agent in agents)
            _list.Items.Add($"{agent.Name}    {agent.Host}:{agent.Port}    {agent.Os}" +
                (agent.Width > 0 && agent.Height > 0 ? $"   {agent.Width} × {agent.Height}" : ""));
        _list.SelectedIndex = 0;
        _list.DoubleClick += (_, _) => Confirm.PerformClick();
    }
}

internal sealed class ResolutionDialog : HostDialog
{
    private readonly NumericUpDown _width;
    private readonly NumericUpDown _height;
    public int ScreenWidth => (int)_width.Value;
    public int ScreenHeight => (int)_height.Value;

    public ResolutionDialog(int width, int height) : base("编辑屏幕尺寸", 204)
    {
        Caption("画布逻辑尺寸", 24, 14, 370, true);
        Caption("宽度", 24, 49, 190);
        Caption("高度", 235, 49, 190);
        _width = Number("宽度", width, 99999, 24, 85, 186, 320);
        _height = Number("高度", height, 99999, 235, 85, 186, 240);
    }
}

internal sealed class DeviceNameDialog : HostDialog
{
    private readonly TextBox _name;
    public string DeviceName => _name.Text;
    public DeviceNameDialog(string name) : base("备注名称", 168)
    {
        Caption("仅在本机显示", 24, 16, 400);
        _name = Place(new TextBox { Text = name, AccessibleName = "备注名称", MaxLength = 100 }, 24, 52, 400, 30);
    }
}

internal sealed class HostSettingsDialog : HostDialog
{
    private readonly CheckBox _mouse;
    private readonly CheckBox _keyboard;
    private readonly CheckBox _only;
    private readonly CheckBox _clipboard;
    private readonly CheckBox _tls;
    private readonly CheckBox _binary;
    private readonly CheckBox _loginStartup;
    private readonly bool _initialLoginStartup;
    private readonly NumericUpDown _frequency;
    private readonly NumericUpDown _port;
    private readonly ComboBox _target;
    private sealed record Target(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    public int MouseHz => (int)_frequency.Value;
    public bool Tls => _tls.Checked;
    public int ListenPort => (int)_port.Value;
    public bool Binary => _binary.Checked;

    public HostSettingsDialog(HostSettings settings, IEnumerable<ScreenNode> nodes, Func<ScreenNode, bool> online)
        : base("设置", 629)
    {
        Caption("输入与同步", 22, 14, 360, true);
        _mouse = Toggle("共享鼠标", settings.MouseSharingEnabled, 50);
        _keyboard = Toggle("共享键盘", settings.KeyboardSharingEnabled, 84);
        _only = Toggle("仅键盘控制，鼠标留在本机", settings.KeyboardOnlyEnabled, 118);
        Caption("键盘目标", 24, 157, 95);
        _target = Place(new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "键盘目标" }, 122, 157, 298, 30);
        _target.Items.Add(new Target("", "当前设备（本机）"));
        foreach (var node in nodes.Where(node => !node.IsLocal))
            _target.Items.Add(new Target(node.DeviceId, node.Name + (online(node) ? "" : "（离线）")));
        if (!string.IsNullOrEmpty(settings.KeyboardTargetDeviceId) &&
            !_target.Items.Cast<Target>().Any(item => item.Id == settings.KeyboardTargetDeviceId))
            _target.Items.Add(new Target(settings.KeyboardTargetDeviceId, "之前选择的设备（离线）"));
        _target.SelectedItem = _target.Items.Cast<Target>().FirstOrDefault(item => item.Id == settings.KeyboardTargetDeviceId) ?? _target.Items[0];
        void RefreshSharing()
        {
            if (!_keyboard.Checked) _only.Checked = false;
            _only.Enabled = _keyboard.Checked;
            _target.Enabled = _keyboard.Checked && _only.Checked;
        }
        _keyboard.CheckedChanged += (_, _) => RefreshSharing();
        _only.CheckedChanged += (_, _) => RefreshSharing();
        RefreshSharing();
        _clipboard = Toggle("同步剪贴板", settings.SyncClipboard, 199);
        Caption("连接与性能", 22, 250, 380, true);
        Caption("本机监听端口", 24, 291, 208);
        _port = Number("本机监听端口", settings.ListenPort, 65535, 290, 291);
        Caption("鼠标发送频率（Hz）", 24, 330, 220);
        _frequency = Number("鼠标发送频率", settings.MouseHz, 240, 290, 330, 130, 30);
        _binary = Toggle("优先使用兼容的独立输入通道（V1）", settings.UseBinaryInput, 369);
        _tls = Toggle("启用 TLS（对端也需开启）", settings.UseTls, 402);
        _binary.Enabled = !_tls.Checked;
        _tls.CheckedChanged += (_, _) => _binary.Enabled = !_tls.Checked;
        Caption("连接与性能选项在重启后对所有连接生效。", 24, 445, 400);
        Caption("启动", 22, 487, 380, true);
        _loginStartup = Toggle("开机启动（登录 Windows 时）", false, 522);
        try
        {
            _initialLoginStartup = _loginStartup.Checked = LoginStartup.IsEnabled();
        }
        catch (Exception ex)
        {
            _loginStartup.Enabled = false;
            _loginStartup.Text = "开机启动（无法读取本机启动项）";
            HostLogger.Error("Cannot read login startup item.", ex);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel || DialogResult != DialogResult.OK || _loginStartup.Checked == _initialLoginStartup) return;
        try
        {
            LoginStartup.SetEnabled(_loginStartup.Checked);
        }
        catch (Exception ex)
        {
            e.Cancel = true;
            MessageBox.Show(this, $"无法更改开机启动：{ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public void Apply(HostSettings settings)
    {
        settings.MouseSharingEnabled = _mouse.Checked;
        settings.KeyboardSharingEnabled = _keyboard.Checked;
        settings.KeyboardOnlyEnabled = _keyboard.Checked && _only.Checked;
        settings.KeyboardTargetDeviceId = (_target.SelectedItem as Target)?.Id ?? "";
        settings.SyncClipboard = _clipboard.Checked;
        settings.ListenPort = ListenPort;
        settings.UseTls = Tls;
        settings.UseBinaryInput = Binary;
        settings.MouseHz = MouseHz;
    }
}

internal sealed class DetailsDialog : HostDialog
{
    public DetailsDialog(string listener, string channel, string sharing, string files, string clipboard, string error)
        : base("运行详情", 380, "关闭", 490)
    {
        string[] labels = ["接收端", "所选连接", "输入共享", "文件传输", "剪贴板", "最近错误"];
        string[] values = [listener, channel, sharing, files, clipboard, string.IsNullOrEmpty(error) ? "暂无" : error];
        for (int index = 0; index < labels.Length; index++)
        {
            Caption(labels[index], 22, 18 + index * 42, 96);
            Caption(values[index], 125, 18 + index * 42, 340, true, index == 5 ? 79 : 30);
        }
        Cancel.Visible = false;
        Confirm.Left = Px(374);
    }
}
