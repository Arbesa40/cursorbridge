using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using CursorBridge.Core;
using Microsoft.Win32;

namespace CursorBridge.Host;

// Desktop window and tray icon entry point
internal static class DesktopUi
{
    public static int Run(bool startMinimized)
    {
        using var single = new Mutex(true, @"Local\CursorBridgeHost", out var first);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (!first)
        {
            MessageBox.Show("CursorBridge is already running. Look for its icon in the taskbar notification area.",
                "CursorBridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        var app = new HostApp();
        var error = app.Start();
        if (error != null)
        {
            MessageBox.Show(error, "CursorBridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return 1;
        }
        using (var form = new MainForm(app, startMinimized))
        {
            Application.Run(form);
        }
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return 0;
    }

    public static Icon LogoIcon(int size = 32)
    {
        using var stream = typeof(DesktopUi).Assembly.GetManifestResourceStream("cursorbridge.ico");
        return stream != null ? new Icon(stream, size, size) : SystemIcons.Application;
    }
}

// Shared monochrome look
internal static class Theme
{
    public static readonly Color Bg = Color.Black;
    public static readonly Color Surface = Color.FromArgb(0x0B, 0x0B, 0x0B);
    public static readonly Color Raised = Color.FromArgb(0x14, 0x14, 0x14);
    public static readonly Color Line = Color.FromArgb(0x26, 0x26, 0x26);
    public static readonly Color Muted = Color.FromArgb(0x8A, 0x8A, 0x8A);
    public static readonly Color Soft = Color.FromArgb(0xC8, 0xC8, 0xC8);
    public static readonly Color Fg = Color.White;

    public static Font Font(float size, FontStyle style = FontStyle.Regular) => new("Segoe UI", size, style);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void DarkTitleBar(Form form)
    {
        try
        {
            var on = 1;
            DwmSetWindowAttribute(form.Handle, 20, ref on, sizeof(int));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    public static Label Text(string text, Color color, float size = 10f, FontStyle style = FontStyle.Regular) => new()
    {
        Text = text,
        ForeColor = color,
        Font = Font(size, style),
        AutoSize = true,
        MaximumSize = new Size(620, 0),
        Margin = new Padding(0, 2, 0, 2),
    };

    public static Label Section(string text) => new()
    {
        Text = string.Join(" ", text.ToUpperInvariant().ToCharArray()),
        ForeColor = Muted,
        Font = Font(7.5f, FontStyle.Bold),
        AutoSize = true,
        Margin = new Padding(0, 0, 0, 10),
    };

    public static Button Primary(string text)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Fg, ForeColor = Bg,
            Font = Font(9.5f, FontStyle.Bold), Padding = new Padding(14, 5, 14, 5), Margin = new Padding(0, 6, 10, 0),
            Cursor = Cursors.Hand, UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Soft;
        b.FlatAppearance.MouseDownBackColor = Muted;
        return b;
    }

    public static Button Secondary(string text)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Bg, ForeColor = Fg,
            Font = Font(9.5f), Padding = new Padding(14, 5, 14, 5), Margin = new Padding(0, 6, 10, 0),
            Cursor = Cursors.Hand, UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderColor = Line;
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.MouseOverBackColor = Raised;
        b.FlatAppearance.MouseDownBackColor = Line;
        return b;
    }

    public static CheckBox Check(string text)
    {
        var c = new CheckBox
        {
            Text = text, AutoSize = true, ForeColor = Fg, BackColor = Color.Transparent, FlatStyle = FlatStyle.Flat,
            Font = Font(10f), Margin = new Padding(0, 5, 0, 5), MaximumSize = new Size(620, 0), Cursor = Cursors.Hand,
        };
        c.FlatAppearance.BorderColor = Muted;
        c.FlatAppearance.CheckedBackColor = Raised;
        c.FlatAppearance.MouseOverBackColor = Raised;
        return c;
    }

    public static RadioButton Radio(string text)
    {
        var r = new RadioButton
        {
            Text = text, AutoSize = true, ForeColor = Fg, BackColor = Color.Transparent, FlatStyle = FlatStyle.Flat,
            Font = Font(10f), Margin = new Padding(0, 4, 14, 4), Cursor = Cursors.Hand,
        };
        r.FlatAppearance.BorderColor = Muted;
        r.FlatAppearance.CheckedBackColor = Raised;
        return r;
    }

    public static TableLayoutPanel Stack()
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true, BackColor = Bg, Padding = new Padding(0, 0, 8, 0) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return t;
    }

    public static void Add(TableLayoutPanel stack, Control c)
    {
        stack.RowCount += 1;
        stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        c.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        stack.Controls.Add(c, 0, stack.RowCount - 1);
    }

    public static FlowLayoutPanel Row() => new()
    {
        AutoSize = true, WrapContents = true, FlowDirection = FlowDirection.LeftToRight, BackColor = Color.Transparent,
        Margin = new Padding(0, 2, 0, 2),
    };
}

// Bordered card holding a vertical flow of controls
internal sealed class Card : Panel
{
    public Card(string? section = null)
    {
        BackColor = Theme.Surface;
        Padding = new Padding(20, 18, 20, 18);
        Margin = new Padding(0, 0, 0, 14);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        DoubleBuffered = true;
        Body = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            BackColor = Color.Transparent,
        };
        Controls.Add(Body);
        if (section != null) Body.Controls.Add(Theme.Section(section));
    }

    public FlowLayoutPanel Body { get; }

    public void Add(params Control[] controls) => Body.Controls.AddRange(controls);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Theme.Line);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Invalidate();
    }
}

// Monochrome tray menu colours
internal sealed class MonoMenuColors : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground => Theme.Raised;
    public override Color ImageMarginGradientBegin => Theme.Raised;
    public override Color ImageMarginGradientMiddle => Theme.Raised;
    public override Color ImageMarginGradientEnd => Theme.Raised;
    public override Color MenuBorder => Theme.Line;
    public override Color MenuItemBorder => Theme.Line;
    public override Color MenuItemSelected => Theme.Line;
    public override Color MenuItemSelectedGradientBegin => Theme.Line;
    public override Color MenuItemSelectedGradientEnd => Theme.Line;
    public override Color SeparatorDark => Theme.Line;
    public override Color SeparatorLight => Theme.Line;
    public override Color CheckBackground => Theme.Line;
    public override Color CheckSelectedBackground => Theme.Line;
    public override Color CheckPressedBackground => Theme.Line;
}

// Main window that hides to the tray when closed
internal sealed class MainForm : Form
{
    private readonly HostApp _app;
    private readonly bool _startMinimized;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _trayMouse;
    private readonly ToolStripMenuItem _trayClipboard;
    private readonly System.Windows.Forms.Timer _refresh;
    private readonly Icon _icon = DesktopUi.LogoIcon(32);
    private readonly Panel _content = new() { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(24, 18, 16, 18) };
    private readonly List<(Label Nav, Control Page)> _pages = new();
    private bool _quitting;
    private bool _shownTrayTip;
    private bool _updatingControls;

    private readonly Label _statusTitle = Theme.Text("", Theme.Fg, 16f, FontStyle.Bold);
    private readonly Label _statusDetail = Theme.Text("", Theme.Soft, 10f);
    private readonly Label _mouseState = Theme.Text("", Theme.Soft, 10f);
    private readonly Label _mouseMode = Theme.Text("", Theme.Muted, 9f);
    private readonly CheckBox _shareMouse = Theme.Check("Share mouse and keyboard with the phone");
    private readonly CheckBox _useDirect = Theme.Check("Direct mode — real mouse and keyboard on the phone (needs USB or Wireless debugging)");
    private readonly CheckBox _shareClipboard = Theme.Check("Share the clipboard (text and images)");
    private readonly Button _testButton = Theme.Secondary("Start test cursor");
    private readonly Button _disconnectButton = Theme.Secondary("Disconnect phone");
    private readonly Label _wifiState = Theme.Text("", Theme.Soft, 10f);
    private readonly CheckBox _useUsb = Theme.Check("USB — set up the cable link automatically (adb)");
    private readonly Label _usbState = Theme.Text("", Theme.Muted, 9f);
    private readonly CheckBox _useBluetooth = Theme.Check("Bluetooth — slower fallback without Wi-Fi or cable");
    private readonly Label _btState = Theme.Text("", Theme.Muted, 9f);

    private readonly LayoutCanvas _canvas;
    private readonly RadioButton[] _edgeButtons;
    private readonly TrackBar _speed = new() { Minimum = 25, Maximum = 400, TickFrequency = 25, SmallChange = 5, LargeChange = 25, Width = 320, BackColor = Theme.Bg, TickStyle = TickStyle.None };
    private readonly Label _speedLabel = Theme.Text("", Theme.Fg, 10f, FontStyle.Bold);

    private readonly ListView _phones = new()
    {
        View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, HideSelection = false, BorderStyle = BorderStyle.None,
        BackColor = Theme.Surface, ForeColor = Theme.Fg, OwnerDraw = true, HeaderStyle = ColumnHeaderStyle.Nonclickable,
        Font = Theme.Font(10f),
    };
    private readonly CheckBox _allowPairing = Theme.Check("Allow new phones to pair");

    private readonly CheckBox _autoStart = Theme.Check("Start CursorBridge when I sign in to Windows");

    private readonly TextBox _log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None,
        BackColor = Theme.Surface, ForeColor = Theme.Soft, Font = new Font(FontFamily.GenericMonospace, 9f),
    };

    private PairingForm? _pairingForm;

    public MainForm(HostApp app, bool startMinimized)
    {
        _app = app;
        _startMinimized = startMinimized;
        Text = "CursorBridge";
        Icon = _icon;
        BackColor = Theme.Bg;
        ForeColor = Theme.Fg;
        Font = Theme.Font(10f);
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(640, 600);
        Size = new Size(760, 720);
        AutoScaleMode = AutoScaleMode.Dpi;

        _canvas = new LayoutCanvas(app) { Dock = DockStyle.Fill, MinimumSize = new Size(300, 220) };
        _edgeButtons = new[] { Edge.Left, Edge.Right, Edge.Top, Edge.Bottom }.Select(e =>
        {
            var r = Theme.Radio(e.ToString());
            r.Tag = e;
            return r;
        }).ToArray();

        var nav = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, BackColor = Theme.Bg, Padding = new Padding(18, 8, 0, 0), WrapContents = false };
        var separator = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Theme.Line };
        Controls.Add(_content);
        Controls.Add(separator);
        Controls.Add(nav);
        Controls.Add(BuildHeader());

        AddPage(nav, "Status", BuildStatusPage());
        AddPage(nav, "Layout", BuildLayoutPage());
        AddPage(nav, "Phones", BuildPhonesPage());
        AddPage(nav, "Settings", BuildSettingsPage());
        AddPage(nav, "Log", BuildLogPage());
        ShowPage(0);

        _trayMouse = new ToolStripMenuItem("Share mouse and keyboard", null, (_, _) => _app.SetMouseSharing(!_app.Capture.Enabled)) { ForeColor = Theme.Fg };
        _trayClipboard = new ToolStripMenuItem("Share clipboard", null, (_, _) => _app.SetClipboardSharing(!_app.Clipboard.Enabled)) { ForeColor = Theme.Fg };
        var menu = new ContextMenuStrip { Renderer = new ToolStripProfessionalRenderer(new MonoMenuColors()), BackColor = Theme.Raised, ForeColor = Theme.Fg };
        menu.Items.Add(new ToolStripMenuItem("Open CursorBridge", null, (_, _) => ShowFromTray()) { ForeColor = Theme.Fg });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_trayMouse);
        menu.Items.Add(_trayClipboard);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Quit", null, (_, _) => Quit()) { ForeColor = Theme.Fg });
        menu.Opening += (_, _) =>
        {
            _trayMouse.Checked = _app.Capture.Enabled;
            _trayClipboard.Checked = _app.Clipboard.Enabled;
        };
        _tray = new NotifyIcon { Icon = _icon, Text = "CursorBridge", Visible = true, ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => ShowFromTray();

        _app.Log += msg => Post(() => AppendLog(msg));
        _app.Notice += msg => Post(() => AppendLog(msg));
        _app.PairingRequested += r => Post(() => ShowPairing(r));
        _app.SessionStarted += s => Post(() =>
        {
            AppendLog($"Connected: {s.DeviceName} via {s.Transport}");
            if (s.NewlyPaired) Balloon("Phone paired", $"{s.DeviceName} is paired and connected.");
            RefreshAll();
        });
        _app.SessionEnded += (s, reason) => Post(() =>
        {
            AppendLog($"Disconnected: {s.DeviceName} ({reason})");
            RefreshAll();
        });
        _app.CaptureChanged += _ => Post(RefreshStatus);
        foreach (var w in _app.Warnings) AppendLog("! " + w);

        _refresh = new System.Windows.Forms.Timer { Interval = 1000 };
        _refresh.Tick += (_, _) => RefreshStatus();
        _refresh.Start();
        RefreshAll();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(this);
    }

    protected override void SetVisibleCore(bool value)
    {
        if (_startMinimized && !IsHandleCreated)
        {
            CreateHandle();
            value = false;
        }
        base.SetVisibleCore(value);
    }

    private Control BuildHeader()
    {
        var header = new Panel { Dock = DockStyle.Top, Height = 78, BackColor = Theme.Bg };
        var logo = new PictureBox
        {
            Image = DesktopUi.LogoIcon(64).ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(42, 42),
            Location = new Point(24, 20), BackColor = Theme.Bg,
        };
        var name = Theme.Text("CursorBridge", Theme.Fg, 15f, FontStyle.Bold);
        name.Location = new Point(78, 18);
        var tagline = Theme.Text("Your PC's mouse, keyboard and clipboard, on your phone.", Theme.Muted, 9f);
        tagline.Location = new Point(80, 46);
        header.Controls.Add(logo);
        header.Controls.Add(name);
        header.Controls.Add(tagline);
        return header;
    }

    private void AddPage(FlowLayoutPanel nav, string title, Control page)
    {
        var index = _pages.Count;
        var label = new Label
        {
            Text = title, AutoSize = true, Font = Theme.Font(10f, FontStyle.Bold), ForeColor = Theme.Muted,
            Margin = new Padding(6, 4, 18, 0), Cursor = Cursors.Hand, Padding = new Padding(0, 0, 0, 6),
        };
        label.Click += (_, _) => ShowPage(index);
        label.Paint += (_, e) =>
        {
            if (label.ForeColor != Theme.Fg) return;
            using var pen = new Pen(Theme.Fg, 2);
            e.Graphics.DrawLine(pen, 0, label.Height - 2, label.Width, label.Height - 2);
        };
        nav.Controls.Add(label);
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        _content.Controls.Add(page);
        _pages.Add((label, page));
    }

    private void ShowPage(int index)
    {
        for (var i = 0; i < _pages.Count; i++)
        {
            var (nav, page) = _pages[i];
            nav.ForeColor = i == index ? Theme.Fg : Theme.Muted;
            nav.Invalidate();
            page.Visible = i == index;
        }
        if (index == 1) _canvas.Invalidate();
        if (index == 2) RefreshPhones();
    }

    private Control BuildStatusPage()
    {
        var stack = Theme.Stack();

        var status = new Card("Status");
        var buttons = Theme.Row();
        buttons.Controls.Add(_testButton);
        buttons.Controls.Add(_disconnectButton);
        status.Add(_statusTitle, _statusDetail, _mouseState, _mouseMode,
            Theme.Text("Stuck on the phone? Press Scroll Lock or Ctrl+Alt+Esc to bring the mouse back.", Theme.Muted, 9f), buttons);
        Theme.Add(stack, status);

        var sharing = new Card("Sharing");
        sharing.Add(_shareMouse, _useDirect, _shareClipboard);
        Theme.Add(stack, sharing);

        var connections = new Card("Connections");
        connections.Add(_wifiState, _useUsb, _usbState, _useBluetooth, _btState,
            Theme.Text("Bluetooth: pair the phone with this PC in Windows Bluetooth settings first.", Theme.Muted, 9f));
        Theme.Add(stack, connections);

        _shareMouse.CheckedChanged += (_, _) => { if (!_updatingControls) _app.SetMouseSharing(_shareMouse.Checked); RefreshStatus(); };
        _shareClipboard.CheckedChanged += (_, _) => { if (!_updatingControls) _app.SetClipboardSharing(_shareClipboard.Checked); };
        _useDirect.CheckedChanged += (_, _) => { if (!_updatingControls) _app.SetDirect(_useDirect.Checked); RefreshStatus(); };
        _useUsb.CheckedChanged += (_, _) => { if (!_updatingControls) _app.SetUsb(_useUsb.Checked); RefreshStatus(); };
        _useBluetooth.CheckedChanged += (_, _) => { if (!_updatingControls) _app.SetBluetooth(_useBluetooth.Checked); RefreshStatus(); };
        _testButton.Click += (_, _) => { _app.ToggleTestPattern(); RefreshStatus(); };
        _disconnectButton.Click += (_, _) => _ = _app.Server.ActiveSession?.EndAsync(CursorBridge.Protocol.ByeReason.Shutdown);
        return stack;
    }

    private Control BuildLayoutPage()
    {
        var grid = new TableLayoutPanel { ColumnCount = 1, RowCount = 6, BackColor = Theme.Bg };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(Theme.Section("Layout"), 0, 0);
        grid.Controls.Add(Theme.Text("Click a monitor to attach the phone to it, then choose the side. The whole edge leads to the phone.", Theme.Soft, 10f), 0, 1);
        grid.Controls.Add(_canvas, 0, 2);

        var edges = Theme.Row();
        edges.Controls.Add(Theme.Text("Phone side", Theme.Muted, 9.5f));
        foreach (var rb in _edgeButtons)
        {
            edges.Controls.Add(rb);
            rb.CheckedChanged += (_, _) =>
            {
                if (_updatingControls || !rb.Checked) return;
                _app.Layout.Edge = (Edge)rb.Tag!;
                _app.SaveLayout();
                _canvas.Invalidate();
            };
        }
        grid.Controls.Add(edges, 0, 3);

        var speedRow = Theme.Row();
        speedRow.Controls.Add(Theme.Text("Cursor speed on the phone", Theme.Muted, 9.5f));
        speedRow.Controls.Add(_speed);
        speedRow.Controls.Add(_speedLabel);
        grid.Controls.Add(speedRow, 0, 4);
        grid.Controls.Add(Theme.Text("100% = the cursor covers the same physical distance on both screens.", Theme.Muted, 9f), 0, 5);
        _speed.ValueChanged += (_, _) =>
        {
            _speedLabel.Text = $"{_speed.Value}%";
            if (_updatingControls) return;
            _app.Layout.Speed = _speed.Value / 100.0;
            _app.SaveLayout();
        };
        _canvas.Changed += RefreshLayoutControls;
        return grid;
    }

    private Control BuildPhonesPage()
    {
        var page = new Panel { BackColor = Theme.Bg };
        _phones.Columns.Add("Phone", 240);
        _phones.Columns.Add("Paired", 170);
        _phones.Columns.Add("Status", 170);
        _phones.DrawColumnHeader += (_, e) =>
        {
            using var bg = new SolidBrush(Theme.Bg);
            e.Graphics.FillRectangle(bg, e.Bounds);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text?.ToUpperInvariant() ?? "", Theme.Font(8f, FontStyle.Bold), e.Bounds, Theme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        };
        _phones.DrawItem += (_, _) => { };
        _phones.DrawSubItem += (_, e) =>
        {
            var selected = e.Item?.Selected == true;
            using var bg = new SolidBrush(selected ? Theme.Line : Theme.Surface);
            e.Graphics.FillRectangle(bg, e.Bounds);
            TextRenderer.DrawText(e.Graphics, e.SubItem?.Text ?? "", _phones.Font, e.Bounds, e.ColumnIndex == 0 ? Theme.Fg : Theme.Soft,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        };

        var listCard = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Padding = new Padding(12) };
        listCard.Controls.Add(_phones);
        listCard.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Line);
            e.Graphics.DrawRectangle(pen, 0, 0, listCard.Width - 1, listCard.Height - 1);
        };

        var top = new Panel { Dock = DockStyle.Top, Height = 30, BackColor = Theme.Bg };
        top.Controls.Add(Theme.Section("Paired phones"));

        var buttons = Theme.Row();
        buttons.Dock = DockStyle.Bottom;
        var forget = Theme.Secondary("Forget selected");
        var forgetAll = Theme.Secondary("Forget all");
        buttons.Controls.Add(forget);
        buttons.Controls.Add(forgetAll);
        buttons.Controls.Add(_allowPairing);
        forget.Click += (_, _) =>
        {
            if (_phones.SelectedItems.Count == 0 || _phones.SelectedItems[0].Tag is not PairedDevice d) return;
            if (Confirm($"Forget {d.DeviceName}? It will need to pair again with a code.")) _app.Forget(d);
            RefreshPhones();
        };
        forgetAll.Click += (_, _) =>
        {
            if (Confirm("Forget all phones? Each will need to pair again with a code.")) _app.ForgetAll();
            RefreshPhones();
        };
        _allowPairing.CheckedChanged += (_, _) => { if (!_updatingControls) _app.Server.Options.AllowPairing = _allowPairing.Checked; };

        page.Controls.Add(listCard);
        page.Controls.Add(buttons);
        page.Controls.Add(top);
        return page;
    }

    private Control BuildSettingsPage()
    {
        var stack = Theme.Stack();

        var general = new Card("General");
        general.Add(_autoStart, Theme.Text("Starts minimised in the notification area.", Theme.Muted, 9f));
        Theme.Add(stack, general);

        var network = new Card("Network");
        var firewall = Theme.Primary("Allow through Windows Firewall");
        network.Add(Theme.Text("Needed once for Wi-Fi. Also set your Wi-Fi network to Private in Windows Settings.", Theme.Soft, 10f), firewall);
        Theme.Add(stack, network);

        var phone = new Card("On the phone");
        phone.Add(Theme.Text(
            "Click = tap · hold = long-press · drag over text = highlight · right click = Back · wheel = scroll\n" +
            "Esc = Back · Alt+Tab = Recent apps · Ctrl+C / Ctrl+V copy and paste between the PC and the phone",
            Theme.Soft, 10f));
        Theme.Add(stack, phone);

        var data = new Card("Data");
        var folder = Theme.Secondary("Open settings folder");
        data.Add(Theme.Text("Pairing keys, layout and settings are stored for your Windows account only.", Theme.Soft, 10f), folder);
        Theme.Add(stack, data);

        _autoStart.Checked = AutoStart.IsEnabled;
        _autoStart.CheckedChanged += (_, _) => AutoStart.Set(_autoStart.Checked);
        firewall.Click += (_, _) => ConfigureFirewall();
        folder.Click += (_, _) => Process.Start(new ProcessStartInfo(_app.DataDir) { UseShellExecute = true });
        return stack;
    }

    private Control BuildLogPage()
    {
        var page = new Panel { BackColor = Theme.Surface, Padding = new Padding(14) };
        page.Controls.Add(_log);
        return page;
    }

    private void RefreshAll()
    {
        RefreshStatus();
        RefreshLayoutControls();
        RefreshPhones();
    }

    private void RefreshStatus()
    {
        var s = _app.Server.ActiveSession;
        _updatingControls = true;
        try
        {
            if (s == null)
            {
                _statusTitle.Text = "○  Waiting for your phone";
                _statusTitle.ForeColor = Theme.Soft;
                _statusDetail.Text = _app.Store.All().Count == 0
                    ? $"Open CursorBridge on the phone and tap \"Find my PC\". This PC appears as \"{_app.Identity.HostName}\"."
                    : "Your paired phone connects automatically when CursorBridge is open on it.";
            }
            else
            {
                _statusTitle.Text = $"●  Connected to {s.DeviceName}";
                _statusTitle.ForeColor = Theme.Fg;
                var link = s.PointerTransport == PointerTransport.Udp ? "fast link" : "reliable link";
                _statusDetail.Text = $"via {s.Transport}  ·  latency {Ui.RttQuality(s.RttMillis)}  ·  {link}";
            }

            var g = _app.Capture.Geometry;
            var monitor = _app.Layout.ResolveMonitor(Monitors.All());
            var edge = _app.Layout.Edge.ToString().ToLowerInvariant();
            var where = monitor == null ? "" : $" of monitor {monitor.Index}";
            _mouseState.Text = !_app.Capture.Enabled ? "Mouse sharing is off."
                : _app.Capture.IsCaptured ? "The mouse and keyboard are controlling the phone."
                : s == null ? $"When the phone connects, move the mouse off the {edge} edge{where}."
                : g == null ? "Waiting for the phone's screen size…"
                : $"Move the mouse off the {edge} edge{where} to use the phone.";
            _mouseMode.Text = "Mouse mode: " + _app.MouseMode;
            _mouseMode.ForeColor = _app.Direct.IsActive ? Theme.Fg : Theme.Muted;

            _shareMouse.Checked = _app.Capture.Enabled;
            _useDirect.Checked = _app.Layout.Direct;
            _shareClipboard.Checked = _app.Clipboard.Enabled;
            _testButton.Text = _app.TestPatternRunning ? "Stop test cursor" : "Start test cursor";
            _disconnectButton.Enabled = s != null;
            var ips = Ui.LocalAddresses();
            _wifiState.Text = ips.Count == 0 ? "Wi-Fi — no network connection" : $"Wi-Fi — ready at {string.Join(", ", ips)}";
            _useUsb.Checked = _app.Layout.Usb;
            _usbState.Text = "      " + (_app.Layout.Usb ? _app.Usb.Status : "off");
            _useBluetooth.Checked = _app.Layout.Bluetooth;
            _btState.Text = "      " + (_app.Layout.Bluetooth ? _app.Bluetooth.Status : "off");
            _allowPairing.Checked = _app.Server.Options.AllowPairing;
        }
        finally
        {
            _updatingControls = false;
        }

        var tip = _app.Capture.IsCaptured ? "CursorBridge — mouse on the phone"
            : s != null ? $"CursorBridge — {s.DeviceName}" : "CursorBridge — waiting for phone";
        _tray.Text = tip.Length > 63 ? tip[..63] : tip;
        Text = tip;
    }

    private void RefreshLayoutControls()
    {
        _updatingControls = true;
        try
        {
            foreach (var rb in _edgeButtons) rb.Checked = (Edge)rb.Tag! == _app.Layout.Edge;
            _speed.Value = Math.Clamp((int)Math.Round(_app.Layout.Speed * 100), _speed.Minimum, _speed.Maximum);
            _speedLabel.Text = $"{_speed.Value}%";
        }
        finally
        {
            _updatingControls = false;
        }
        _canvas.Invalidate();
    }

    private void RefreshPhones()
    {
        var active = _app.Server.ActiveSession;
        _phones.BeginUpdate();
        _phones.Items.Clear();
        foreach (var d in _app.Store.All())
        {
            var connected = active != null && active.DeviceId.AsSpan().SequenceEqual(d.DeviceId);
            _phones.Items.Add(new ListViewItem(new[]
            {
                d.DeviceName, d.PairedAt.LocalDateTime.ToString("g"), connected ? $"connected · {active!.Transport}" : "",
            }) { Tag = d });
        }
        _phones.EndUpdate();
    }

    private void ShowPairing(PairingRequest request)
    {
        _pairingForm?.Close();
        ShowFromTray();
        Balloon("Pairing request", $"{request.DeviceName} wants to pair. Compare the code {request.FormattedSas}.");
        _pairingForm = new PairingForm(request);
        _pairingForm.Show(this);
        _ = request.Decision.ContinueWith(_ => Post(() => _pairingForm?.Close()), TaskScheduler.Default);
    }

    private void ConfigureFirewall()
    {
        const string cmd =
            "/c netsh advfirewall firewall delete rule name=\"CursorBridge control\" & " +
            "netsh advfirewall firewall delete rule name=\"CursorBridge UDP\" & " +
            "netsh advfirewall firewall add rule name=\"CursorBridge control\" dir=in action=allow protocol=TCP localport=48651 profile=private & " +
            "netsh advfirewall firewall add rule name=\"CursorBridge UDP\" dir=in action=allow protocol=UDP localport=48650,48652 profile=private";
        try
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", cmd) { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
            p?.WaitForExit(15000);
            MessageBox.Show(this, "Firewall rules added for private networks.", "CursorBridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private void AppendLog(string msg)
    {
        if (_log.TextLength > 200_000) _log.Text = _log.Text[^100_000..];
        _log.AppendText($"{DateTime.Now:HH:mm:ss}  {msg}{Environment.NewLine}");
    }

    private void Balloon(string title, string text)
    {
        _tray.BalloonTipTitle = title;
        _tray.BalloonTipText = text;
        _tray.ShowBalloonTip(4000);
    }

    private bool Confirm(string text) =>
        MessageBox.Show(this, text, "CursorBridge", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;

    private void Post(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(a);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private void Quit()
    {
        _quitting = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_quitting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!_shownTrayTip)
            {
                _shownTrayTip = true;
                Balloon("CursorBridge is still running", "It keeps sharing in the background. Right-click the tray icon to quit.");
            }
            return;
        }
        _refresh.Stop();
        _tray.Visible = false;
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Dispose();
            _refresh.Dispose();
        }
        base.Dispose(disposing);
    }
}

// Shows the pairing code and asks to confirm
internal sealed class PairingForm : Form
{
    public PairingForm(PairingRequest request)
    {
        Text = "Pair with " + request.DeviceName;
        Icon = DesktopUi.LogoIcon(32);
        BackColor = Theme.Bg;
        ForeColor = Theme.Fg;
        Font = Theme.Font(10f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        TopMost = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(28, 22, 28, 22);

        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, BackColor = Theme.Bg };
        flow.Controls.Add(Theme.Section("Pairing request"));
        flow.Controls.Add(Theme.Text($"{request.DeviceName} wants to pair with this PC.", Theme.Fg, 11f, FontStyle.Bold));
        flow.Controls.Add(Theme.Text("Check that the phone shows exactly this code:", Theme.Soft, 10f));
        var code = Theme.Text(request.FormattedSas, Theme.Fg, 34f, FontStyle.Bold);
        code.Font = new Font("Consolas", 34f, FontStyle.Bold);
        code.Margin = new Padding(0, 10, 0, 10);
        flow.Controls.Add(code);
        var buttons = Theme.Row();
        var pair = Theme.Primary("Codes match — pair");
        var reject = Theme.Secondary("Don't pair");
        pair.Click += (_, _) => { request.Accept(); Close(); };
        reject.Click += (_, _) => { request.Reject(); Close(); };
        buttons.Controls.Add(pair);
        buttons.Controls.Add(reject);
        flow.Controls.Add(buttons);
        flow.Controls.Add(Theme.Text("The request expires after 2 minutes.", Theme.Muted, 9f));
        Controls.Add(flow);
        AcceptButton = pair;
        CancelButton = reject;
        FormClosed += (_, _) => { if (request.IsPending) request.Reject(); };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(this);
    }
}

// Draws the monitors and the attached phone
internal sealed class LayoutCanvas : Control
{
    private readonly HostApp _app;
    private readonly List<(MonitorDesc Monitor, RectangleF Rect)> _hits = new();

    public LayoutCanvas(HostApp app)
    {
        _app = app;
        DoubleBuffered = true;
        ResizeRedraw = true;
        Cursor = Cursors.Hand;
        BackColor = Theme.Surface;
    }

    public event Action? Changed;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.Surface);
        using (var frame = new Pen(Theme.Line)) g.DrawRectangle(frame, 0, 0, Width - 1, Height - 1);
        _hits.Clear();
        var monitors = Monitors.All();
        if (monitors.Count == 0) return;
        var chosen = _app.Layout.ResolveMonitor(monitors);

        var info = _app.Server.ActiveSession?.DeviceInfo;
        var refH = chosen?.Bounds.Height ?? 1080;
        float phoneW, phoneH;
        if (info != null && info.WidthPx > 0)
        {
            var scale = refH * 0.55f / Math.Max(info.WidthPx, info.HeightPx);
            phoneW = info.WidthPx * scale;
            phoneH = info.HeightPx * scale;
        }
        else
        {
            phoneH = refH * 0.55f;
            phoneW = phoneH * 0.46f;
        }

        RectangleF? phone = null;
        if (chosen != null)
        {
            var b = chosen.Bounds;
            var cx = b.Left + b.Width / 2f;
            var cy = b.Top + b.Height / 2f;
            const float gap = 30;
            phone = _app.Layout.Edge switch
            {
                Edge.Right => new RectangleF(b.Right + gap, cy - phoneH / 2, phoneW, phoneH),
                Edge.Left => new RectangleF(b.Left - gap - phoneW, cy - phoneH / 2, phoneW, phoneH),
                Edge.Top => new RectangleF(cx - phoneW / 2, b.Top - gap - phoneH, phoneW, phoneH),
                _ => new RectangleF(cx - phoneW / 2, b.Bottom + gap, phoneW, phoneH),
            };
        }

        var all = monitors.Select(m => new RectangleF(m.Bounds.Left, m.Bounds.Top, m.Bounds.Width, m.Bounds.Height)).ToList();
        if (phone is { } pr) all.Add(pr);
        var minX = all.Min(r => r.Left);
        var minY = all.Min(r => r.Top);
        var maxX = all.Max(r => r.Right);
        var maxY = all.Max(r => r.Bottom);
        const float margin = 28;
        var k = Math.Min((Width - 2 * margin) / Math.Max(1, maxX - minX), (Height - 2 * margin) / Math.Max(1, maxY - minY));
        var ox = margin + ((Width - 2 * margin) - (maxX - minX) * k) / 2;
        var oy = margin + ((Height - 2 * margin) - (maxY - minY) * k) / 2;
        RectangleF Map(RectangleF r) => new(ox + (r.Left - minX) * k, oy + (r.Top - minY) * k, r.Width * k, r.Height * k);

        using var monitorFill = new SolidBrush(Theme.Raised);
        using var chosenFill = new SolidBrush(Color.FromArgb(0x1E, 0x1E, 0x1E));
        using var border = new Pen(Theme.Line, 1.5f);
        using var chosenBorder = new Pen(Theme.Muted, 1.5f);
        using var accent = new Pen(Theme.Fg, 4f);
        using var text = new SolidBrush(Theme.Soft);
        using var font = new Font("Segoe UI", 10f, FontStyle.Bold);
        using var small = new Font("Segoe UI", 8f, FontStyle.Bold);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        foreach (var m in monitors)
        {
            var r = Map(new RectangleF(m.Bounds.Left, m.Bounds.Top, m.Bounds.Width, m.Bounds.Height));
            _hits.Add((m, r));
            var isChosen = m == chosen;
            using var path = RoundedRect(r, 6);
            g.FillPath(isChosen ? chosenFill : monitorFill, path);
            g.DrawPath(isChosen ? chosenBorder : border, path);
            g.DrawString($"{m.Index}{(m.Primary ? "  main" : "")}\n{m.Bounds.Width}×{m.Bounds.Height}", font, text, r, center);
        }

        if (chosen != null && phone is { } p)
        {
            var b = Map(new RectangleF(chosen.Bounds.Left, chosen.Bounds.Top, chosen.Bounds.Width, chosen.Bounds.Height));
            switch (_app.Layout.Edge)
            {
                case Edge.Right: g.DrawLine(accent, b.Right, b.Top + 4, b.Right, b.Bottom - 4); break;
                case Edge.Left: g.DrawLine(accent, b.Left, b.Top + 4, b.Left, b.Bottom - 4); break;
                case Edge.Top: g.DrawLine(accent, b.Left + 4, b.Top, b.Right - 4, b.Top); break;
                default: g.DrawLine(accent, b.Left + 4, b.Bottom, b.Right - 4, b.Bottom); break;
            }
            var pr2 = Map(p);
            using var phoneFill = new SolidBrush(Theme.Fg);
            using var phonePath = RoundedRect(pr2, Math.Min(pr2.Width, pr2.Height) * 0.14f);
            g.FillPath(phoneFill, phonePath);
            using var dark = new SolidBrush(Theme.Bg);
            g.DrawString(_app.Server.ActiveSession?.DeviceName ?? "Phone", small, dark, pr2, center);
        }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        foreach (var (m, r) in _hits)
        {
            if (!r.Contains(e.Location)) continue;
            _app.Layout.MonitorDevice = m.Device;
            _app.SaveLayout();
            Invalidate();
            Changed?.Invoke();
            return;
        }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var d = Math.Max(1, radius * 2);
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

// Start with Windows through the per user Run key
internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "CursorBridge";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) is string;
        }
    }

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on && Environment.ProcessPath is { } exe) key.SetValue(Name, $"\"{exe}\" --minimized");
        else key.DeleteValue(Name, false);
    }
}
