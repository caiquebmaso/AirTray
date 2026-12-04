using System;
using System.Runtime.InteropServices;

namespace AirTray;

internal static class BtAudioTopologyConnector
{
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IDeviceTopology = new("2A07407E-6497-4A18-9787-32F79BD0D98F");
    private static readonly Guid IID_IKsControl = new("28F54685-06FD-11D2-B27A-00A0C9223196");
    private static readonly Guid KSPROPSETID_BtAudio = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");

    private const uint CLSCTX_ALL = 23;
    private const uint DEVICE_STATEMASK_ALL = 0x0000000F;
    private const uint STGM_READ = 0;
    private const uint KSPROPERTY_TYPE_GET = 0x00000001;
    private const uint KSPROPERTY_ONESHOT_RECONNECT = 0;
    private const uint KSPROPERTY_ONESHOT_DISCONNECT = 1;

    private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14
    };

    public static bool TryOneShot(string deviceName, bool disconnect, Action<string>? log = null)
    {
        bool anySuccess = false;
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;

        try
        {
            var type = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (type == null) return false;
            enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(type);
            if (enumerator == null) return false;

            // 0 = eRender (speakers/headphones)
            int hr = enumerator.EnumAudioEndpoints(0, DEVICE_STATEMASK_ALL, out collection);
            if (hr != 0 || collection == null)
            {
                log?.Invoke($"EnumAudioEndpoints failed: 0x{hr:X8}");
                return false;
            }

            collection.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? dev = null;
                IPropertyStore? props = null;
                try
                {
                    collection.Item(i, out dev);
                    if (dev == null) continue;

                    dev.OpenPropertyStore(STGM_READ, out props);
                    string? friendly = GetStringProperty(props, PKEY_Device_FriendlyName);
                    if (string.IsNullOrWhiteSpace(friendly) ||
                        !friendly.Contains(deviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    log?.Invoke($"Found audio endpoint: '{friendly}'");
                    if (SendBtAudioProperty(dev, disconnect ? KSPROPERTY_ONESHOT_DISCONNECT : KSPROPERTY_ONESHOT_RECONNECT, log))
                    {
                        anySuccess = true;
                    }
                }
                finally
                {
                    if (props != null) Marshal.ReleaseComObject(props);
                    if (dev != null) Marshal.ReleaseComObject(dev);
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"BtAudioTopologyConnector error: {ex.Message}");
        }
        finally
        {
            if (collection != null) Marshal.ReleaseComObject(collection);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }

        return anySuccess;
    }

    private static bool SendBtAudioProperty(IMMDevice dev, uint propertyId, Action<string>? log)
    {
        object? topoObj = null;
        IConnector? conn = null;
        IConnector? connectedTo = null;
        IDeviceTopology? adapterTopo = null;
        object? ksObj = null;

        try
        {
            Guid iidTopo = IID_IDeviceTopology;
            int hr = dev.Activate(ref iidTopo, CLSCTX_ALL, IntPtr.Zero, out topoObj);
            if (hr != 0 || topoObj is not IDeviceTopology topo)
            {
                log?.Invoke($"  Activate(IDeviceTopology) failed: 0x{hr:X8}");
                return false;
            }

            hr = topo.GetConnector(0, out conn);
            if (hr != 0 || conn == null)
            {
                log?.Invoke($"  GetConnector(0) failed: 0x{hr:X8}");
                return false;
            }

            hr = conn.GetConnectedTo(out connectedTo);
            if (hr != 0 || connectedTo == null)
            {
                log?.Invoke($"  GetConnectedTo failed: 0x{hr:X8}");
                return false;
            }

            if (connectedTo is not IPart part)
            {
                log?.Invoke("  ConnectedTo is not IPart");
                return false;
            }

            hr = part.GetTopologyObject(out adapterTopo);
            if (hr != 0 || adapterTopo == null)
            {
                log?.Invoke($"  GetTopologyObject failed: 0x{hr:X8}");
                return false;
            }

            hr = adapterTopo.GetDeviceId(out string adapterId);
            log?.Invoke($"  Adapter topology deviceId={adapterId} (hr=0x{hr:X8})");

            // Get IMMDevice for the adapter topology and activate IKsControl on it, or QI IKsControl directly
            if (adapterTopo is IKsControl directKs)
            {
                return InvokeKs(directKs, propertyId, log);
            }

            var enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (enumType != null && Activator.CreateInstance(enumType) is IMMDeviceEnumerator enumerator)
            {
                try
                {
                    hr = enumerator.GetDevice(adapterId, out var adapterDev);
                    if (hr == 0 && adapterDev != null)
                    {
                        try
                        {
                            Guid iidKs = IID_IKsControl;
                            hr = adapterDev.Activate(ref iidKs, CLSCTX_ALL, IntPtr.Zero, out ksObj);
                            if (hr == 0 && ksObj is IKsControl ks)
                            {
                                return InvokeKs(ks, propertyId, log);
                            }
                            log?.Invoke($"  adapterDev.Activate(IKsControl) failed: 0x{hr:X8}");
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(adapterDev);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(enumerator);
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"  SendBtAudioProperty exception: {ex.Message}");
        }
        finally
        {
            if (ksObj != null) Marshal.ReleaseComObject(ksObj);
            if (adapterTopo != null) Marshal.ReleaseComObject(adapterTopo);
            if (connectedTo != null) Marshal.ReleaseComObject(connectedTo);
            if (conn != null) Marshal.ReleaseComObject(conn);
            if (topoObj != null) Marshal.ReleaseComObject(topoObj);
        }

        return false;
    }

    private static bool InvokeKs(IKsControl ks, uint propertyId, Action<string>? log)
    {
        var prop = new KSPROPERTY
        {
            Set = KSPROPSETID_BtAudio,
            Id = propertyId,
            Flags = KSPROPERTY_TYPE_GET
        };
        int hr = ks.KsProperty(ref prop, (uint)Marshal.SizeOf<KSPROPERTY>(), IntPtr.Zero, 0, out _);
        log?.Invoke($"  KsProperty(id={propertyId}) -> hr=0x{hr:X8}");
        return hr == 0;
    }

    private static string? GetStringProperty(IPropertyStore? store, PROPERTYKEY key)
    {
        if (store == null) return null;
        var prop = new PROPVARIANT();
        try
        {
            if (store.GetValue(ref key, ref prop) == 0 && prop.vt == 31 && prop.pwszVal != IntPtr.Zero)
                return Marshal.PtrToStringUni(prop.pwszVal);
        }
        finally
        {
            PropVariantClear(ref prop);
        }
        return null;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pwszVal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KSPROPERTY
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(uint dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(uint dataFlow, uint role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceTopology
    {
        [PreserveSig] int GetConnectorCount(out uint pCount);
        [PreserveSig] int GetConnector(uint nIndex, out IConnector ppConnector);
        [PreserveSig] int GetSubunitCount(out uint pCount);
        [PreserveSig] int GetSubunit(uint nIndex, [MarshalAs(UnmanagedType.IUnknown)] out object ppSubunit);
        [PreserveSig] int GetPartById(uint nId, out IPart ppPart);
        [PreserveSig] int GetDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string ppwstrDeviceId);
    }

    [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IConnector
    {
        [PreserveSig] int GetType(out uint pType);
        [PreserveSig] int GetDataFlow(out uint pFlow);
        [PreserveSig] int ConnectTo(IConnector pConnectTo);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected([MarshalAs(UnmanagedType.Bool)] out bool pbConnected);
        [PreserveSig] int GetConnectedTo(out IConnector ppConTo);
    }

    [ComImport, Guid("AE2DE0E4-5BCA-4F2D-AA46-5D13F8FDB3A9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPart
    {
        [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string ppwstrName);
        [PreserveSig] int GetLocalId(out uint pnId);
        [PreserveSig] int GetGlobalId([MarshalAs(UnmanagedType.LPWStr)] out string ppwstrGlobalId);
        [PreserveSig] int GetPartType(out uint pPartType);
        [PreserveSig] int GetSubType(out Guid pSubType);
        [PreserveSig] int GetControlInterfaceCount(out uint pCount);
        [PreserveSig] int GetControlInterface(uint nIndex, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterfaceDesc);
        [PreserveSig] int EnumPartsIncoming([MarshalAs(UnmanagedType.IUnknown)] out object ppParts);
        [PreserveSig] int EnumPartsOutgoing([MarshalAs(UnmanagedType.IUnknown)] out object ppParts);
        [PreserveSig] int GetTopologyObject(out IDeviceTopology ppTopology);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KSPROPERTY Property, uint PropertyLength, IntPtr PropertyData, uint DataLength, out uint BytesReturned);
    }
}
