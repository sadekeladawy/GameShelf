using System.Runtime.InteropServices;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

/// <summary>
/// Lightweight zero-NuGet Windows playback device enumerator & switcher using documented COM
/// IMMDeviceEnumerator plus defensive IPolicyConfig fallback (fails gracefully if unavailable).
/// </summary>
public sealed class WindowsAudioDeviceHelper : IAudioDeviceProvider
{
    private const int ERender = 0;
    private const int DeviceStateActive = 0x00000001;
    private const int StgmRead = 0;

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid ClsidPolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");

    private static readonly PropertyKey PKeyDeviceFriendlyName = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptr;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection? ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint pcDevices);

        [PreserveSig]
        int Item(uint nDevice, out IMMDevice? ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);

        [PreserveSig]
        int OpenPropertyStore(int stgmAccess, out IPropertyStore? ppProperties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? ppstrId);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint cProps);

        [PreserveSig]
        int GetAt(uint iProp, out PropertyKey pkey);

        [PreserveSig]
        int GetValue(ref PropertyKey key, out PropVariant pv);
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat(string pszDeviceName, int bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat(string pszDeviceName);
        [PreserveSig] int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string pszDeviceName, int bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode(string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode(string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string pszDeviceName, int bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue(string pszDeviceName, int bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int role);
    }

    public string? GetDefaultPlaybackDeviceId()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (type is null) return null;
            enumerator = Activator.CreateInstance(type) as IMMDeviceEnumerator;
            if (enumerator is null) return null;

            if (enumerator.GetDefaultAudioEndpoint(ERender, 0, out device) == 0 && device is not null)
            {
                if (device.GetId(out var id) == 0 && !string.IsNullOrWhiteSpace(id))
                {
                    return id;
                }
            }
        }
        catch { }
        finally
        {
            ReleaseComSafe(device);
            ReleaseComSafe(enumerator);
        }

        return null;
    }

    public IReadOnlyList<AudioOutputDeviceInfo> GetPlaybackDevices()
    {
        var list = new List<AudioOutputDeviceInfo>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            var defaultId = GetDefaultPlaybackDeviceId();
            var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (type is null) return list;
            enumerator = Activator.CreateInstance(type) as IMMDeviceEnumerator;
            if (enumerator is null) return list;

            if (enumerator.EnumAudioEndpoints(ERender, DeviceStateActive, out collection) != 0 || collection is null)
            {
                return list;
            }

            if (collection.GetCount(out uint count) != 0) return list;

            for (uint i = 0; i < count; i++)
            {
                IMMDevice? dev = null;
                IPropertyStore? store = null;
                try
                {
                    if (collection.Item(i, out dev) != 0 || dev is null) continue;
                    if (dev.GetId(out var id) != 0 || string.IsNullOrWhiteSpace(id)) continue;

                    string friendlyName = id;
                    if (dev.OpenPropertyStore(StgmRead, out store) == 0 && store is not null)
                    {
                        var key = PKeyDeviceFriendlyName;
                        if (store.GetValue(ref key, out var pv) == 0)
                        {
                            try
                            {
                                if (pv.vt == 31 && pv.ptr != IntPtr.Zero) // VT_LPWSTR
                                {
                                    friendlyName = Marshal.PtrToStringUni(pv.ptr) ?? id;
                                }
                            }
                            finally
                            {
                                _ = PropVariantClear(ref pv);
                            }
                        }
                    }

                    bool isDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
                    list.Add(new AudioOutputDeviceInfo(id, friendlyName, isDefault));
                }
                catch { }
                finally
                {
                    ReleaseComSafe(store);
                    ReleaseComSafe(dev);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseComSafe(collection);
            ReleaseComSafe(enumerator);
        }

        return list;
    }

    public bool SetDefaultPlaybackDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        object? obj = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidPolicyConfigClient);
            if (type is null) return false;
            obj = Activator.CreateInstance(type);
            if (obj is IPolicyConfig policy)
            {
                // Apply to Console (0), Multimedia (1), and Communications (2) roles
                int hr0 = policy.SetDefaultEndpoint(deviceId, 0);
                int hr1 = policy.SetDefaultEndpoint(deviceId, 1);
                _ = policy.SetDefaultEndpoint(deviceId, 2);
                return hr0 == 0 || hr1 == 0;
            }
        }
        catch
        {
            // Graceful fallback when unsupported by current Windows build / test host
        }
        finally
        {
            ReleaseComSafe(obj);
        }

        return false;
    }

    private static void ReleaseComSafe(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try { Marshal.ReleaseComObject(comObj); } catch { }
        }
    }
}
