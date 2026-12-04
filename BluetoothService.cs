using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Media.Audio;
using Windows.Storage.Streams;

namespace AirTray;

public enum DeviceCategory
{
    Headphones,
    Speaker,
    Mouse,
    Keyboard,
    Gamepad,
    Phone,
    Computer,
    Other
}

public sealed class BtDeviceModel
{
    public string Name { get; set; } = "Dispositivo";
    public ulong Address { get; set; }
    public string AddressFormatted => FormatMac(Address);
    public string? WinRtId { get; set; }
    public bool IsConnected { get; set; }
    public bool IsPaired { get; set; }
    public bool IsAudio { get; set; }
    public bool IsFavorite { get; set; }
    public bool IsBusy { get; set; }
    public int? BatteryPercent { get; set; }
    public string? FastPairBattery { get; set; }
    public DeviceCategory Category { get; set; } = DeviceCategory.Other;
    public string FavoriteGlyph => IsFavorite ? "\uE735" : "\uE734"; // Solid Star / Outline Star
    public string CategoryGlyph => Category switch
    {
        DeviceCategory.Headphones => "\uE7F6", // Headphone
        DeviceCategory.Speaker => "\uE7F5",    // Speakers
        DeviceCategory.Mouse => "\uE962",      // Mouse
        DeviceCategory.Keyboard => "\uE765",   // Keyboard
        DeviceCategory.Gamepad => "\uE7FC",    // Game
        DeviceCategory.Phone => "\uE8EA",      // CellPhone
        DeviceCategory.Computer => "\uE7F8",   // ThisPC
        _ => "\uE702"                          // Bluetooth
    };

    public string StatusText
    {
        get
        {
            if (IsBusy) return "Processando...";
            if (!IsPaired) return "Disponível para parear";
            if (IsConnected)
            {
                if (!string.IsNullOrEmpty(FastPairBattery))
                    return $"Conectado · {FastPairBattery}";
                if (BatteryPercent.HasValue)
                    return $"Conectado · {BatteryPercent}%";
                return "Conectado";
            }
            return "Pareado · Desconectado";
        }
    }

    public static string FormatMac(ulong addr)
    {
        var bytes = BitConverter.GetBytes(addr);
        return $"{bytes[5]:X2}:{bytes[4]:X2}:{bytes[3]:X2}:{bytes[2]:X2}:{bytes[1]:X2}:{bytes[0]:X2}";
    }
}

public sealed class BluetoothService : IDisposable
{
    private static readonly Guid AudioSinkGuid = new("0000110B-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HandsfreeGuid = new("0000111E-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HeadsetGuid = new("00001108-0000-1000-8000-00805F9B34FB");
    private static readonly Guid AvrcpTargetGuid = new("0000110C-0000-1000-8000-00805F9B34FB");
    private static readonly Guid AvrcpControllerGuid = new("0000110E-0000-1000-8000-00805F9B34FB");
    private static readonly Guid FastPairServiceUuid = new("0000FE2C-0000-1000-8000-00805F9B34FB");

    private Radio? _btRadio;
    private BluetoothLEAdvertisementWatcher? _bleWatcher;
    private DeviceWatcher? _scanWatcher;
    private DeviceWatcher? _pairedWatcher;

    // Cooldown map to avoid auto-reconnecting immediately after user manually disconnects
    private readonly ConcurrentDictionary<ulong, DateTime> _manualDisconnectCooldown = new();
    private readonly ConcurrentDictionary<ulong, DateTime> _autoConnectAttempted = new();
    private readonly ConcurrentDictionary<ulong, DateTime> _visibleDevices = new();
    private readonly ConcurrentDictionary<string, (string Text, DateTime Seen)> _fastPairCache = new();
    private readonly ConcurrentDictionary<string, BtDeviceModel> _discoveredDevices = new();
    private readonly ConcurrentDictionary<ulong, AudioPlaybackConnection> _audioConnections = new();
    private readonly SemaphoreSlim _autoConnectLock = new(1, 1);

    public bool AutoConnectEnabled { get; set; } = true;
    public List<ulong> FavoriteAddresses { get; set; } = new();
    public event Action? DevicesChanged;
    public event Action<string>? StatusMessage;

    public async Task InitializeAsync()
    {
        try
        {
            var access = await Radio.RequestAccessAsync();
            if (access == RadioAccessStatus.Allowed)
            {
                var radios = await Radio.GetRadiosAsync();
                _btRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
                if (_btRadio != null)
                {
                    _btRadio.StateChanged += (_, _) => DevicesChanged?.Invoke();
                }
            }
        }
        catch
        {
            // Fallback: radio control unavailable
        }

        StartBleWatcher();
        StartPairedWatcher();
    }

    private void StartPairedWatcher()
    {
        try
        {
            string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            _pairedWatcher = DeviceInformation.CreateWatcher(
                selector,
                new[] { "System.Devices.Aep.IsConnected" },
                DeviceInformationKind.AssociationEndpoint);

            _pairedWatcher.Added += (_, _) => DevicesChanged?.Invoke();
            _pairedWatcher.Updated += (_, _) => DevicesChanged?.Invoke();
            _pairedWatcher.Removed += (_, _) => DevicesChanged?.Invoke();
            _pairedWatcher.Start();
        }
        catch
        {
            // Ignore if watcher cannot start
        }
    }

    public bool IsRadioOn => _btRadio == null || _btRadio.State == RadioState.On;

    public async Task<bool> SetRadioAsync(bool on)
    {
        if (_btRadio == null) return false;
        try
        {
            var result = await _btRadio.SetStateAsync(on ? RadioState.On : RadioState.Off);
            DevicesChanged?.Invoke();
            return result == RadioAccessStatus.Allowed;
        }
        catch
        {
            return false;
        }
    }

    private void StartBleWatcher()
    {
        try
        {
            _bleWatcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Passive
            };
            _bleWatcher.Received += OnBleAdvertisementReceived;
            _bleWatcher.Start();
        }
        catch
        {
            // BLE watcher might fail if Bluetooth radio is off
        }
    }

    private void OnBleAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        try
        {
            foreach (var sd in args.Advertisement.DataSections)
            {
                if (sd.DataType == 0x16 && sd.Data.Length >= 4) // Service Data 16-bit UUID
                {
                    using var reader = DataReader.FromBuffer(sd.Data);
                    reader.ByteOrder = ByteOrder.LittleEndian;
                    ushort uuid16 = reader.ReadUInt16();
                    if (uuid16 == 0xFE2C)
                    {
                        byte[] payload = new byte[sd.Data.Length - 2];
                        reader.ReadBytes(payload);
                        string? parsed = TryParseFastPairBattery(payload);
                        if (!string.IsNullOrEmpty(parsed))
                        {
                            string key = args.Advertisement.LocalName ?? args.BluetoothAddress.ToString("X12");
                            _fastPairCache[key] = (parsed, DateTime.UtcNow);
                            _fastPairCache["LAST_FP"] = (parsed, DateTime.UtcNow);
                        }
                    }
                }
            }

            if (AutoConnectEnabled && IsRadioOn)
            {
                _ = TryAutoConnectFromAdvertisementAsync(args.BluetoothAddress, args.Advertisement.LocalName);
            }
        }
        catch
        {
            // Ignore malformed BLE packets
        }
    }

    private static string? TryParseFastPairBattery(byte[] data)
    {
        // Fast Pair battery notification format: look for 0x33 / 0x34 / 0x30 style 3-byte battery payload
        // Common JBL / Google Fast Pair: flags/type nibble 0x33 or 0x34 followed by 3 bytes (L, R, Case)
        for (int i = 0; i <= data.Length - 4; i++)
        {
            byte header = data[i];
            if ((header & 0xF0) == 0x30 && (header & 0x0F) == 0x03)
            {
                int l = data[i + 1] & 0x7F;
                int r = data[i + 2] & 0x7F;
                int c = data[i + 3] & 0x7F;
                var parts = new List<string>();
                if (l <= 100) parts.Add($"E:{l}%");
                if (r <= 100) parts.Add($"D:{r}%");
                if (c <= 100) parts.Add($"Estojo:{c}%");
                if (parts.Count > 0) return string.Join(" ", parts);
            }
        }
        return null;
    }

    private async Task TryAutoConnectFromAdvertisementAsync(ulong bleAddr, string? localName)
    {
        var paired = GetClassicPairedDevicesWin32();
        var match = paired.FirstOrDefault(d =>
            d.IsAudio &&
            (d.Address == bleAddr ||
             (!string.IsNullOrWhiteSpace(localName) &&
              (localName.Contains(d.Name, StringComparison.OrdinalIgnoreCase) ||
               d.Name.Contains(localName.Replace("-LE", "", StringComparison.OrdinalIgnoreCase).Trim(), StringComparison.OrdinalIgnoreCase)))));

        if (match == null) return;

        // Mark this paired audio device as currently visible/in-range
        _visibleDevices[match.Address] = DateTime.UtcNow;

        if (!await _autoConnectLock.WaitAsync(0)) return;
        try
        {
            var candidate = PickHighestPriorityCandidate(paired);
            if (candidate == null) return;

            // If top candidate is NOT a favorite, give favorites a brief 2s window to appear first
            if (!FavoriteAddresses.Contains(candidate.Address))
            {
                await Task.Delay(2000);
                paired = GetClassicPairedDevicesWin32();
                candidate = PickHighestPriorityCandidate(paired);
                if (candidate == null) return;
            }

            _autoConnectAttempted[candidate.Address] = DateTime.UtcNow;
            bool ok = await ConnectDeviceAsync(candidate);
            if (ok)
            {
                string tag = FavoriteAddresses.Contains(candidate.Address) ? " (Favorito)" : "";
                StatusMessage?.Invoke($"Conectado automaticamente{tag}: {candidate.Name}");
            }
            DevicesChanged?.Invoke();
            _ = Task.Delay(1500).ContinueWith(_ => DevicesChanged?.Invoke());
        }
        finally
        {
            _autoConnectLock.Release();
        }
    }

    private BtDeviceModel? PickHighestPriorityCandidate(List<BtDeviceModel> paired)
    {
        var now = DateTime.UtcNow;
        var candidates = paired
            .Where(d => d.IsAudio && !d.IsConnected)
            .Where(d => _visibleDevices.TryGetValue(d.Address, out var seen) && (now - seen).TotalSeconds <= 15)
            .Where(d => !_manualDisconnectCooldown.TryGetValue(d.Address, out var cd) || now >= cd)
            .Where(d => !_autoConnectAttempted.TryGetValue(d.Address, out var last) || (now - last).TotalSeconds >= 20)
            .OrderByDescending(d => FavoriteAddresses.Contains(d.Address))
            .ThenBy(d =>
            {
                int idx = FavoriteAddresses.IndexOf(d.Address);
                return idx >= 0 ? idx : int.MaxValue;
            })
            .ToList();

        return candidates.FirstOrDefault();
    }

    public async Task<List<BtDeviceModel>> GetPairedDevicesAsync()
    {
        var result = new Dictionary<ulong, BtDeviceModel>();

        // 1. Classic Bluetooth devices via Win32 bthprops.cpl
        foreach (var dev in GetClassicPairedDevicesWin32())
        {
            result[dev.Address] = dev;
        }

        // 2. WinRT BLE paired devices (merge or add)
        try
        {
            string bleSelector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
            var bleInfos = await DeviceInformation.FindAllAsync(bleSelector, new[]
            {
                "System.Devices.Aep.DeviceAddress",
                "System.Devices.Aep.IsConnected"
            });

            foreach (var info in bleInfos)
            {
                if (string.IsNullOrWhiteSpace(info.Name)) continue;
                ulong addr = ParseMacFromProps(info.Properties);
                if (addr == 0) continue;

                bool isConn = info.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var cObj) && cObj is bool b && b;
                if (result.TryGetValue(addr, out var existing))
                {
                    existing.IsConnected |= isConn;
                    if (string.IsNullOrEmpty(existing.WinRtId)) existing.WinRtId = info.Id;
                }
                else
                {
                    result[addr] = new BtDeviceModel
                    {
                        Name = info.Name,
                        Address = addr,
                        WinRtId = info.Id,
                        IsConnected = isConn,
                        IsPaired = true,
                        IsAudio = GuessIsAudio(info.Name, 0),
                        Category = GuessCategory(info.Name, 0)
                    };
                }
            }
        }
        catch
        {
            // Ignore WinRT enumeration failures when radio is off
        }

        // 3. Native Windows Battery % via PnP DeviceInformation
        await PopulateBatteryLevelsAsync(result);

        // 4. Attach Fast Pair battery if fresh (< 30s) & favorite flag
        foreach (var dev in result.Values)
        {
            dev.IsFavorite = FavoriteAddresses.Contains(dev.Address);
            if (dev.IsConnected && dev.IsAudio)
            {
                if (_fastPairCache.TryGetValue("LAST_FP", out var fp) && (DateTime.UtcNow - fp.Seen).TotalSeconds < 30)
                {
                    dev.FastPairBattery = fp.Text;
                }
            }
        }

        return result.Values
            .OrderByDescending(d => d.IsFavorite)
            .ThenByDescending(d => d.IsConnected)
            .ThenByDescending(d => d.IsAudio)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task PopulateBatteryLevelsAsync(Dictionary<ulong, BtDeviceModel> devices)
    {
        try
        {
            const string batProp = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
            const string macProp = "DEVPKEY_Bluetooth_DeviceAddress";
            var pnpInfos = await DeviceInformation.FindAllAsync(
                "System.Devices.InterfaceClassGuid:=\"{00000000-0000-0000-0000-000000000000}\" OR System.Devices.ClassGuid:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\"",
                new[] { batProp, macProp, "System.Devices.Aep.DeviceAddress" },
                DeviceInformationKind.Device);

            foreach (var info in pnpInfos)
            {
                if (!info.Properties.TryGetValue(batProp, out var batObj) || batObj == null) continue;
                int bat = Convert.ToInt32(batObj);
                if (bat < 0 || bat > 100) continue;

                ulong addr = ParseMacFromProps(info.Properties);
                if (addr != 0 && devices.TryGetValue(addr, out var dev))
                {
                    dev.BatteryPercent = bat;
                }
                else
                {
                    var byName = devices.Values.FirstOrDefault(d =>
                        d.IsConnected &&
                        !string.IsNullOrWhiteSpace(info.Name) &&
                        info.Name.Contains(d.Name, StringComparison.OrdinalIgnoreCase));
                    if (byName != null) byName.BatteryPercent = bat;
                }
            }
        }
        catch
        {
            // Battery property is optional
        }
    }

    public async Task<bool> ConnectDeviceAsync(BtDeviceModel device)
    {
        _manualDisconnectCooldown.TryRemove(device.Address, out _);

        return await Task.Run(async () =>
        {
            bool connected = false;

            if (device.IsAudio)
            {
                // Step 1: Official Windows Bluetooth Audio driver reconnect (KSPROPERTY_ONESHOT_RECONNECT)
                connected = BtAudioTopologyConnector.TryOneShot(device.Name, disconnect: false, LogDiag);

                // Step 2: Fallback / wake ACL + ensure Win32 audio service states are enabled
                if (!connected)
                {
                    try
                    {
                        using var btDev = await BluetoothDevice.FromBluetoothAddressAsync(device.Address);
                        if (btDev != null)
                        {
                            await btDev.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
                        }
                    }
                    catch { }

                    var info = CreateDeviceInfoStruct(device.Address);
                    BluetoothSetServiceState(IntPtr.Zero, ref info, AudioSinkGuid, BLUETOOTH_SERVICE_ENABLE);
                    BluetoothSetServiceState(IntPtr.Zero, ref info, HandsfreeGuid, BLUETOOTH_SERVICE_ENABLE);
                    BluetoothSetServiceState(IntPtr.Zero, ref info, AvrcpControllerGuid, BLUETOOTH_SERVICE_ENABLE);

                    connected = BtAudioTopologyConnector.TryOneShot(device.Name, disconnect: false, LogDiag);
                }
            }
            else
            {
                try
                {
                    using var btDev = await BluetoothDevice.FromBluetoothAddressAsync(device.Address);
                    if (btDev != null)
                    {
                        var rf = await btDev.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
                        connected = rf.Services.Count > 0;
                    }
                }
                catch { }

                if (!connected)
                {
                    try
                    {
                        using var bleDev = await BluetoothLEDevice.FromBluetoothAddressAsync(device.Address);
                        if (bleDev != null)
                        {
                            var gatt = await bleDev.GetGattServicesAsync(BluetoothCacheMode.Uncached);
                            connected = gatt.Services.Count > 0;
                        }
                    }
                    catch { }
                }
            }

            // Poll briefly for OS connection state confirmation (TWS earbuds can take 1-2s)
            for (int i = 0; i < 4; i++)
            {
                var refreshed = GetClassicPairedDevicesWin32().FirstOrDefault(d => d.Address == device.Address);
                if (refreshed != null && refreshed.IsConnected) return true;
                if (connected) break;
                await Task.Delay(450);
            }

            return connected;
        });
    }

    private static void LogDiag(string msg)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirTray");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "connect.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\n");
        }
        catch { }
    }

    private async Task<bool> TryOpenAudioPlaybackConnectionAsync(BtDeviceModel device)
    {
        try
        {
            if (_audioConnections.TryGetValue(device.Address, out var existing))
            {
                if (existing.State == AudioPlaybackConnectionState.Opened)
                    return true;
                _audioConnections.TryRemove(device.Address, out _);
                existing.Dispose();
            }

            string selector = AudioPlaybackConnection.GetDeviceSelector();
            var infos = await DeviceInformation.FindAllAsync(selector, new[] { "System.Devices.Aep.DeviceAddress", "System.Devices.Aep.ContainerId", "System.Devices.ContainerId" });
            string macHex = device.Address.ToString("X12");
            LogDiag($"TryOpenAudioPlaybackConnectionAsync for {device.Name} ({macHex}): found {infos.Count} audio endpoints");
            foreach (var i in infos)
            {
                LogDiag($"  Endpoint: Name='{i.Name}' Id='{i.Id}'");
            }

            var target = infos.FirstOrDefault(i =>
                i.Id.Contains(macHex, StringComparison.OrdinalIgnoreCase) ||
                ParseMacFromProps(i.Properties) == device.Address ||
                (!string.IsNullOrWhiteSpace(i.Name) &&
                 (i.Name.Equals(device.Name, StringComparison.OrdinalIgnoreCase) ||
                  i.Name.Contains(device.Name, StringComparison.OrdinalIgnoreCase))));

            if (target == null)
            {
                LogDiag("  No matching AudioPlaybackConnection endpoint found.");
                return false;
            }

            LogDiag($"  Matched endpoint: {target.Name} ({target.Id})");
            var conn = AudioPlaybackConnection.TryCreateFromId(target.Id);
            if (conn == null)
            {
                LogDiag("  TryCreateFromId returned null.");
                return false;
            }

            conn.StateChanged += (_, _) =>
            {
                LogDiag($"  AudioPlaybackConnection StateChanged: {conn.State}");
                DevicesChanged?.Invoke();
            };
            await conn.StartAsync();
            var openResult = await conn.OpenAsync();
            LogDiag($"  OpenAsync Status={openResult.Status} ExtendedError={openResult.ExtendedError}");
            if (openResult.Status == AudioPlaybackConnectionOpenResultStatus.Success)
            {
                _audioConnections[device.Address] = conn;
                return true;
            }

            conn.Dispose();
        }
        catch (Exception ex)
        {
            LogDiag($"  Exception: {ex}");
        }
        return false;
    }

    public async Task<bool> DisconnectDeviceAsync(BtDeviceModel device)
    {
        _manualDisconnectCooldown[device.Address] = DateTime.UtcNow.AddSeconds(60);

        return await Task.Run(async () =>
        {
            if (device.IsAudio && BtAudioTopologyConnector.TryOneShot(device.Name, disconnect: true, LogDiag))
            {
                await Task.Delay(400);
                var refreshed = GetClassicPairedDevicesWin32().FirstOrDefault(d => d.Address == device.Address);
                if (refreshed == null || !refreshed.IsConnected)
                    return true;
            }

            bool closedAudioConn = false;
            if (_audioConnections.TryRemove(device.Address, out var conn))
            {
                try
                {
                    conn.Dispose();
                    closedAudioConn = true;
                }
                catch { }
            }

            if (closedAudioConn)
            {
                await Task.Delay(400);
                var refreshed = GetClassicPairedDevicesWin32().FirstOrDefault(d => d.Address == device.Address);
                if (refreshed == null || !refreshed.IsConnected)
                    return true;
            }

            var info = CreateDeviceInfoStruct(device.Address);
            uint r1 = BluetoothSetServiceState(IntPtr.Zero, ref info, AudioSinkGuid, BLUETOOTH_SERVICE_DISABLE);
            uint r2 = BluetoothSetServiceState(IntPtr.Zero, ref info, HandsfreeGuid, BLUETOOTH_SERVICE_DISABLE);
            uint r3 = BluetoothSetServiceState(IntPtr.Zero, ref info, HeadsetGuid, BLUETOOTH_SERVICE_DISABLE);
            uint r4 = BluetoothSetServiceState(IntPtr.Zero, ref info, AvrcpControllerGuid, BLUETOOTH_SERVICE_DISABLE);
            uint r5 = BluetoothSetServiceState(IntPtr.Zero, ref info, AvrcpTargetGuid, BLUETOOTH_SERVICE_DISABLE);
            return closedAudioConn || r1 == 0 || r2 == 0 || r3 == 0 || r4 == 0 || r5 == 0;
        });
    }

    public void StartNearbyScan(Action<List<BtDeviceModel>> onUpdated)
    {
        StopNearbyScan();
        _discoveredDevices.Clear();

        try
        {
            string selector = BluetoothDevice.GetDeviceSelectorFromPairingState(false);
            _scanWatcher = DeviceInformation.CreateWatcher(
                selector,
                new[] { "System.Devices.Aep.DeviceAddress", "System.Devices.Aep.CanPair" },
                DeviceInformationKind.AssociationEndpoint);

            _scanWatcher.Added += (_, info) =>
            {
                if (string.IsNullOrWhiteSpace(info.Name)) return;
                ulong addr = ParseMacFromProps(info.Properties);
                _discoveredDevices[info.Id] = new BtDeviceModel
                {
                    Name = info.Name,
                    Address = addr,
                    WinRtId = info.Id,
                    IsPaired = false,
                    IsConnected = false,
                    IsAudio = GuessIsAudio(info.Name, 0),
                    Category = GuessCategory(info.Name, 0)
                };
                onUpdated(_discoveredDevices.Values.OrderBy(d => d.Name).ToList());
            };

            _scanWatcher.Removed += (watcher, update) =>
            {
                if (_discoveredDevices.TryRemove(update.Id, out _))
                {
                    onUpdated(_discoveredDevices.Values.OrderBy(d => d.Name).ToList());
                }
            };

            _scanWatcher.Start();
        }
        catch
        {
            // Ignore if radio is off
        }
    }

    public void StopNearbyScan()
    {
        try
        {
            if (_scanWatcher != null)
            {
                if (_scanWatcher.Status == DeviceWatcherStatus.Started || _scanWatcher.Status == DeviceWatcherStatus.EnumerationCompleted)
                    _scanWatcher.Stop();
                _scanWatcher = null;
            }
        }
        catch { }
    }

    public async Task<bool> PairAndConnectAsync(BtDeviceModel device)
    {
        if (string.IsNullOrEmpty(device.WinRtId)) return false;
        try
        {
            var info = await DeviceInformation.CreateFromIdAsync(device.WinRtId);
            if (info == null) return false;

            var pairingResult = await info.Pairing.PairAsync(DevicePairingProtectionLevel.None);
            if (pairingResult.Status == DevicePairingResultStatus.Paired ||
                pairingResult.Status == DevicePairingResultStatus.AlreadyPaired)
            {
                device.IsPaired = true;
                return await ConnectDeviceAsync(device);
            }
        }
        catch { }
        return false;
    }

    private List<BtDeviceModel> GetClassicPairedDevicesWin32()
    {
        var list = new List<BtDeviceModel>();
        var searchParams = new BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
            fReturnAuthenticated = true,
            fReturnRemembered = true,
            fReturnUnknown = false,
            fReturnConnected = true,
            fIssueInquiry = false,
            cTimeoutMultiplier = 0,
            hRadio = IntPtr.Zero
        };

        var devInfo = new BLUETOOTH_DEVICE_INFO
        {
            dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>()
        };

        IntPtr hFind = BluetoothFindFirstDevice(ref searchParams, ref devInfo);
        if (hFind == IntPtr.Zero) return list;

        try
        {
            do
            {
                string name = devInfo.szName?.Trim() ?? "Dispositivo Bluetooth";
                uint cod = devInfo.ulClassofDevice;
                list.Add(new BtDeviceModel
                {
                    Name = name,
                    Address = devInfo.Address,
                    IsConnected = devInfo.fConnected,
                    IsPaired = devInfo.fAuthenticated || devInfo.fRemembered,
                    IsAudio = GuessIsAudio(name, cod),
                    Category = GuessCategory(name, cod)
                });
            }
            while (BluetoothFindNextDevice(hFind, ref devInfo));
        }
        finally
        {
            BluetoothFindDeviceClose(hFind);
        }

        return list;
    }

    private static bool GuessIsAudio(string name, uint cod)
    {
        uint majorClass = (cod >> 8) & 0x1F;
        if (majorClass == 0x04) return true; // Audio/Video
        string n = name.ToLowerInvariant();
        return n.Contains("jbl") || n.Contains("buds") || n.Contains("airpods") ||
               n.Contains("head") || n.Contains("fone") || n.Contains("pod") ||
               n.Contains("speaker") || n.Contains("sound") || n.Contains("audio") ||
               n.Contains("tws") || n.Contains("sony") || n.Contains("galaxy");
    }

    private static DeviceCategory GuessCategory(string name, uint cod)
    {
        uint major = (cod >> 8) & 0x1F;
        uint minor = (cod >> 2) & 0x3F;
        if (major == 0x04)
        {
            if (minor is 1 or 2 or 6) return DeviceCategory.Headphones;
            return DeviceCategory.Speaker;
        }
        if (major == 0x05)
        {
            if ((minor & 0x20) != 0) return DeviceCategory.Mouse;
            if ((minor & 0x10) != 0) return DeviceCategory.Keyboard;
            if ((minor & 0x02) != 0) return DeviceCategory.Gamepad;
        }
        if (major == 0x02) return DeviceCategory.Phone;
        if (major == 0x01) return DeviceCategory.Computer;

        string n = name.ToLowerInvariant();
        if (n.Contains("mouse")) return DeviceCategory.Mouse;
        if (n.Contains("key") || n.Contains("teclado")) return DeviceCategory.Keyboard;
        if (n.Contains("xbox") || n.Contains("dualsense") || n.Contains("controller")) return DeviceCategory.Gamepad;
        if (n.Contains("speaker") || n.Contains("caixa") || n.Contains("flip") || n.Contains("charge")) return DeviceCategory.Speaker;
        if (GuessIsAudio(name, cod)) return DeviceCategory.Headphones;
        return DeviceCategory.Other;
    }

    private static ulong ParseMacFromProps(IReadOnlyDictionary<string, object> props)
    {
        foreach (var key in new[] { "System.Devices.Aep.DeviceAddress", "DEVPKEY_Bluetooth_DeviceAddress" })
        {
            if (props.TryGetValue(key, out var val) && val is string s)
            {
                string clean = s.Replace(":", "").Replace("-", "").Trim();
                if (clean.Length == 12 && ulong.TryParse(clean, System.Globalization.NumberStyles.HexNumber, null, out ulong parsed))
                    return parsed;
            }
        }
        return 0;
    }

    private static BLUETOOTH_DEVICE_INFO CreateDeviceInfoStruct(ulong address) => new()
    {
        dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(),
        Address = address
    };

    public void Dispose()
    {
        StopNearbyScan();
        try { _pairedWatcher?.Stop(); } catch { }
        try { _bleWatcher?.Stop(); } catch { }
        foreach (var conn in _audioConnections.Values)
        {
            try { conn.Dispose(); } catch { }
        }
        _audioConnections.Clear();
    }

    #region Win32 bthprops.cpl P/Invoke

    private const uint BLUETOOTH_SERVICE_DISABLE = 0x00;
    private const uint BLUETOOTH_SERVICE_ENABLE = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
    {
        public int dwSize;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
        public byte cTimeoutMultiplier;
        public IntPtr hRadio;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_DEVICE_INFO
    {
        public int dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
        public SYSTEMTIME stLastSeen;
        public SYSTEMTIME stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string szName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS pbtsp, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("bthprops.cpl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextDevice(IntPtr hFind, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("bthprops.cpl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindDeviceClose(IntPtr hFind);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern uint BluetoothSetServiceState(
        IntPtr hRadio,
        ref BLUETOOTH_DEVICE_INFO pbtdi,
        in Guid pGuidService,
        uint dwServiceFlags);

    #endregion
}
