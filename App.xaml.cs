using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace AirTray;

public partial class App : System.Windows.Application
{
    private Mutex? _mutex;
    private BluetoothService? _btService;
    private TrayIconHelper? _tray;
    private MainWindow? _mainWindow;
    private AppSettings _settings = new();
    private DispatcherTimer? _pollTimer;

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirTray");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}\n\n");
        }
        catch { }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogCrash("AppDomain.UnhandledException", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        if (e.Args.Contains("--test-connect", StringComparer.OrdinalIgnoreCase))
        {
            var svc = new BluetoothService();
            await svc.InitializeAsync();
            var list = await svc.GetPairedDevicesAsync();
            var target = list.FirstOrDefault(d => d.IsAudio);
            if (target != null)
                await svc.ConnectDeviceAsync(target);
            svc.Dispose();
            Shutdown();
            return;
        }

        if (e.Args.Contains("--diag", StringComparer.OrdinalIgnoreCase))
        {
            var svc = new BluetoothService();
            await svc.InitializeAsync();
            var list = await svc.GetPairedDevicesAsync();
            Console.WriteLine($"RadioOn={svc.IsRadioOn} Count={list.Count}");
            foreach (var d in list)
                Console.WriteLine($"- {d.Name} | Addr={d.AddressFormatted} | Connected={d.IsConnected} | Audio={d.IsAudio} | Bat={d.BatteryPercent} | FP={d.FastPairBattery}");
            svc.Dispose();
            Shutdown();
            return;
        }

        _mutex = new Mutex(true, "AirTray_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        _settings = AppSettings.Load();
        _btService = new BluetoothService
        {
            AutoConnectEnabled = _settings.AutoConnect,
            FavoriteAddresses = _settings.FavoriteAddresses
        };

        await _btService.InitializeAsync();

        _tray = new TrayIconHelper(_settings.AutoConnect, AppSettings.IsStartupEnabled());
        _mainWindow = new MainWindow(_btService, _settings);

        _tray.LeftClickRequested += ToggleFlyout;
        _tray.ToggleBluetoothRequested += async () =>
        {
            await _btService.SetRadioAsync(!_btService.IsRadioOn);
            await RefreshStateAsync();
        };
        _tray.AutoConnectToggled += enabled =>
        {
            _settings.AutoConnect = enabled;
            _settings.Save();
            _btService.AutoConnectEnabled = enabled;
            _mainWindow?.SyncAutoConnectToggle(enabled);
        };
        _tray.StartupToggled += enabled => AppSettings.SetStartupEnabled(enabled);
        _tray.OpenWindowsSettingsRequested += OpenWindowsBluetoothSettings;
        _tray.ExitRequested += () =>
        {
            _pollTimer?.Stop();
            _tray.Dispose();
            _btService.Dispose();
            Shutdown();
        };

        _btService.DevicesChanged += () => Dispatcher.InvokeAsync(async () => await RefreshStateAsync());
        _btService.StatusMessage += msg => Dispatcher.InvokeAsync(() => _tray?.ShowToast("AirTray", msg));

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _pollTimer.Tick += async (_, _) =>
        {
            _pollTimer.Interval = (_mainWindow != null && _mainWindow.IsVisible)
                ? TimeSpan.FromSeconds(1.5)
                : TimeSpan.FromSeconds(6);
            await RefreshStateAsync();
        };
        _pollTimer.Start();

        await RefreshStateAsync();

        // Show flyout immediately if launched interactively (without --tray)
        if (!e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase))
        {
            _mainWindow.ShowFlyout();
        }
    }

    private void ToggleFlyout()
    {
        if (_mainWindow == null) return;
        if (_mainWindow.IsVisible)
            _mainWindow.HideFlyout();
        else
            _mainWindow.ShowFlyout();
    }

    private bool _isRefreshing;

    private async Task RefreshStateAsync()
    {
        if (_btService == null || _tray == null || _isRefreshing) return;
        _isRefreshing = true;
        try
        {
            var devices = await _btService.GetPairedDevicesAsync();
            var connected = devices.Where(d => d.IsConnected).ToList();
            _tray.UpdateState(_btService.IsRadioOn, connected.Count, connected.FirstOrDefault()?.Name);

            if (_mainWindow != null && _mainWindow.IsVisible)
            {
                _mainWindow.UpdateDevices(devices);
            }
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    public static void OpenWindowsBluetoothSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch { }
    }
}
