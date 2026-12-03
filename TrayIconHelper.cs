using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BlueMenu;

public sealed class TrayIconHelper : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _toggleBtItem;
    private readonly ToolStripMenuItem _autoConnectItem;
    private readonly ToolStripMenuItem _startupItem;
    private Icon? _currentIcon;

    public event Action? LeftClickRequested;
    public event Action? ToggleBluetoothRequested;
    public event Action<bool>? AutoConnectToggled;
    public event Action<bool>? StartupToggled;
    public event Action? OpenWindowsSettingsRequested;
    public event Action? ExitRequested;

    public TrayIconHelper(bool autoConnect, bool startWithWindows)
    {
        var menu = new ContextMenuStrip();
        menu.BackColor = Color.FromArgb(24, 27, 36);
        menu.ForeColor = Color.White;
        menu.ShowImageMargin = false;

        var openItem = new ToolStripMenuItem("Abrir BlueMenu (Ctrl+Alt+B)");
        openItem.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        openItem.Click += (_, _) => LeftClickRequested?.Invoke();

        _toggleBtItem = new ToolStripMenuItem("Desligar Bluetooth");
        _toggleBtItem.Click += (_, _) => ToggleBluetoothRequested?.Invoke();

        _autoConnectItem = new ToolStripMenuItem("Auto-conectar áudio")
        {
            Checked = autoConnect,
            CheckOnClick = true
        };
        _autoConnectItem.CheckedChanged += (_, _) => AutoConnectToggled?.Invoke(_autoConnectItem.Checked);

        _startupItem = new ToolStripMenuItem("Iniciar com o Windows")
        {
            Checked = startWithWindows,
            CheckOnClick = true
        };
        _startupItem.CheckedChanged += (_, _) => StartupToggled?.Invoke(_startupItem.Checked);

        var winSettingsItem = new ToolStripMenuItem("Configurações do Windows...");
        winSettingsItem.Click += (_, _) => OpenWindowsSettingsRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("Sair");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_toggleBtItem);
        menu.Items.Add(_autoConnectItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(winSettingsItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _currentIcon = CreateBluetoothIcon(radioOn: true, connectedCount: 0);
        _notifyIcon = new NotifyIcon
        {
            Icon = _currentIcon,
            Text = "BlueMenu — Bluetooth Rápido",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                LeftClickRequested?.Invoke();
        };
    }

    public void UpdateState(bool radioOn, int connectedCount, string? primaryName)
    {
        _toggleBtItem.Text = radioOn ? "Desligar Bluetooth" : "Ligar Bluetooth";

        string tip = !radioOn
            ? "BlueMenu — Bluetooth desligado"
            : connectedCount > 0 && !string.IsNullOrEmpty(primaryName)
                ? $"BlueMenu — {primaryName}"
                : "BlueMenu — Pronto para conectar";

        if (tip.Length > 63) tip = tip[..63];
        _notifyIcon.Text = tip;

        var oldIcon = _currentIcon;
        _currentIcon = CreateBluetoothIcon(radioOn, connectedCount);
        _notifyIcon.Icon = _currentIcon;
        oldIcon?.Dispose();
    }

    public void ShowToast(string title, string message)
    {
        _notifyIcon.ShowBalloonTip(2500, title, message, ToolTipIcon.Info);
    }

    private static Icon CreateBluetoothIcon(bool radioOn, int connectedCount)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Clean native monochrome Bluetooth rune (no colored square background)
        Color runeColor = radioOn
            ? Color.FromArgb(245, 255, 255, 255)
            : Color.FromArgb(130, 180, 180, 180);

        using var pen = new Pen(runeColor, 2.3f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        g.DrawLine(pen, 15, 5, 15, 27);
        g.DrawLine(pen, 15, 5, 22, 11);
        g.DrawLine(pen, 22, 11, 9, 21);
        g.DrawLine(pen, 15, 27, 22, 21);
        g.DrawLine(pen, 22, 21, 9, 11);

        // Subtle Fluent cyan indicator dot when connected
        if (radioOn && connectedCount > 0)
        {
            using var dotBrush = new SolidBrush(Color.FromArgb(255, 96, 205, 255));
            using var borderPen = new Pen(Color.FromArgb(220, 24, 24, 24), 1.5f);
            g.FillEllipse(dotBrush, 21, 20, 8, 8);
            g.DrawEllipse(borderPen, 21, 20, 8, 8);
        }

        IntPtr hIcon = bmp.GetHicon();
        return (Icon)Icon.FromHandle(hIcon).Clone();
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _currentIcon?.Dispose();
    }
}
