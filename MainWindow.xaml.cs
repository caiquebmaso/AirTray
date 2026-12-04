using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace AirTray;

public partial class MainWindow : Window
{
    private const int HotkeyId = 0xB10E;
    private const uint ModControl = 0x0002;
    private const uint ModAlt = 0x0001;
    private const uint VkB = 0x42;

    private readonly BluetoothService _btService;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _autoHideTimer;
    private bool _suppressToggleEvents;
    private bool _isScanning;
    private bool _isFadingOut;

    public MainWindow(BluetoothService btService, AppSettings settings)
    {
        InitializeComponent();
        _btService = btService;
        _settings = settings;

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _autoHideTimer.Tick += (_, _) =>
        {
            if (IsMouseOver || _isScanning)
            {
                ResetAutoHideTimer();
                return;
            }
            FadeOutAndHide();
        };

        MouseEnter += (_, _) =>
        {
            _autoHideTimer.Stop();
            if (_isFadingOut)
            {
                _isFadingOut = false;
                BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
                SlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
                    new DoubleAnimation(0, TimeSpan.FromMilliseconds(120)));
            }
        };
        MouseLeave += (_, _) =>
        {
            if (IsVisible && !_isFadingOut)
                ResetAutoHideTimer();
        };

        _suppressToggleEvents = true;
        AutoConnectCheck.IsChecked = _settings.AutoConnect;
        RadioToggle.IsChecked = _btService.IsRadioOn;
        _suppressToggleEvents = false;

        // Ensure HWND is created so global hotkey Ctrl+Alt+B works even before first open
        var helper = new WindowInteropHelper(this);
        helper.EnsureHandle();
        HwndSource.FromHwnd(helper.Handle)?.AddHook(WndProc);
        RegisterHotKey(helper.Handle, HotkeyId, ModControl | ModAlt, VkB);
    }

    public void ShowFlyout()
    {
        _suppressToggleEvents = true;
        RadioToggle.IsChecked = _btService.IsRadioOn;
        _suppressToggleEvents = false;

        _ = ReloadDevicesAsync();

        // Position above taskbar bottom-right
        var workArea = SystemParameters.WorkArea;
        Opacity = 0;
        Show();
        UpdateLayout();

        Left = workArea.Right - ActualWidth - 10;
        Top = workArea.Bottom - ActualHeight - 10;

        Activate();

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160));
        var slide = new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(OpacityProperty, fade);
        SlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slide);
        _isFadingOut = false;
        ResetAutoHideTimer();
    }

    private void ResetAutoHideTimer()
    {
        _autoHideTimer.Stop();
        _autoHideTimer.Start();
    }

    private void FadeOutAndHide()
    {
        if (!IsVisible || _isFadingOut) return;
        _isFadingOut = true;
        _autoHideTimer.Stop();

        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(350))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var slide = new DoubleAnimation(0, 8, TimeSpan.FromMilliseconds(350))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fade.Completed += (_, _) =>
        {
            if (_isFadingOut)
            {
                _isFadingOut = false;
                if (_isScanning) StopScan();
                Hide();
            }
        };
        BeginAnimation(OpacityProperty, fade);
        SlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slide);
    }

    public void HideFlyout()
    {
        _autoHideTimer.Stop();
        _isFadingOut = false;
        if (_isScanning) StopScan();
        Hide();
    }

    public void SyncAutoConnectToggle(bool enabled)
    {
        _suppressToggleEvents = true;
        AutoConnectCheck.IsChecked = enabled;
        _suppressToggleEvents = false;
    }

    private string _lastRenderSignature = "";

    public void UpdateDevices(List<BtDeviceModel> devices)
    {
        string sig = $"{_btService.IsRadioOn}|" + string.Join(";", devices.Select(d =>
            $"{d.Address}:{d.IsConnected}:{d.IsFavorite}:{d.IsBusy}:{d.StatusText}"));

        if (sig == _lastRenderSignature && PairedList.ItemsSource != null)
            return;

        _lastRenderSignature = sig;
        PairedList.ItemsSource = null;
        PairedList.ItemsSource = devices;
        EmptyStateText.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (!_btService.IsRadioOn)
        {
            HeaderSubtitle.Text = "Bluetooth desligado";
        }
        else
        {
            var connected = devices.Where(d => d.IsConnected).ToList();
            HeaderSubtitle.Text = connected.Count > 0
                ? $"Conectado a {string.Join(", ", connected.Select(c => c.Name))}"
                : $"{devices.Count} dispositivo(s) pareado(s)";
        }

        // Re-align bottom edge if window height changed
        if (IsVisible)
        {
            UpdateLayout();
            var workArea = SystemParameters.WorkArea;
            Top = workArea.Bottom - ActualHeight - 10;
        }
    }

    private async Task ReloadDevicesAsync()
    {
        var devices = await _btService.GetPairedDevicesAsync();
        UpdateDevices(devices);
    }

    private async void RadioToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;
        bool wantOn = RadioToggle.IsChecked == true;
        HeaderSubtitle.Text = wantOn ? "Ligando Bluetooth..." : "Desligando Bluetooth...";
        await _btService.SetRadioAsync(wantOn);
        await Task.Delay(500);
        await ReloadDevicesAsync();
    }

    private async void DeviceAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not BtDeviceModel dev) return;
        dev.IsBusy = true;
        PairedList.Items.Refresh();

        bool ok;
        try
        {
            if (dev.IsConnected)
                ok = await _btService.DisconnectDeviceAsync(dev);
            else
                ok = await _btService.ConnectDeviceAsync(dev);
        }
        finally
        {
            dev.IsBusy = false;
        }

        await ReloadDevicesAsync();
        if (!ok)
        {
            HeaderSubtitle.Text = $"Falha ao {(dev.IsConnected ? "desconectar" : "conectar")} {dev.Name}";
        }
    }

    private async void FavoriteToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not BtDeviceModel dev) return;
        _settings.ToggleFavorite(dev.Address);
        _btService.FavoriteAddresses = _settings.FavoriteAddresses;
        await ReloadDevicesAsync();
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        await ReloadDevicesAsync();
    }

    private void ScanBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanning)
        {
            StopScan();
            return;
        }

        _isScanning = true;
        ScanBtnLabel.Text = "Parar busca...";
        _btService.StartNearbyScan(nearby =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                NearbyList.ItemsSource = nearby;
                UpdateLayout();
                var workArea = SystemParameters.WorkArea;
                Top = workArea.Bottom - ActualHeight - 10;
            });
        });
    }

    private void StopScan()
    {
        _isScanning = false;
        ScanBtnLabel.Text = "Procurar";
        _btService.StopNearbyScan();
    }

    private async void PairDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not BtDeviceModel dev) return;
        btn.IsEnabled = false;
        btn.Content = "Pareando...";
        bool ok = await _btService.PairAndConnectAsync(dev);
        if (ok) StopScan();
        await ReloadDevicesAsync();
    }

    private void AutoConnectCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvents) return;
        bool enabled = AutoConnectCheck.IsChecked == true;
        _settings.AutoConnect = enabled;
        _settings.Save();
        _btService.AutoConnectEnabled = enabled;
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        HideFlyout();
        App.OpenWindowsBluetoothSettings();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        HideFlyout();
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        HideFlyout();
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            HideFlyout();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_HOTKEY = 0x0312;
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            if (IsVisible) HideFlyout();
            else ShowFlyout();
            handled = true;
        }
        return IntPtr.Zero;
    }

    protected override void OnClosed(EventArgs e)
    {
        var helper = new WindowInteropHelper(this);
        UnregisterHotKey(helper.Handle, HotkeyId);
        base.OnClosed(e);
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
