using System.Runtime.InteropServices;
using System.Text;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

/// <summary>
/// Zero-dependency native Windows Power Plan helper using powrprof.dll (no admin rights required
/// to enumerate or switch between existing system power schemes).
/// </summary>
public sealed class WindowsPowerPlanHelper : IPowerPlanProvider
{
    private const uint AccessScheme = 16; // ACCESS_SCHEME
    private const uint ErrorSuccess = 0;
    private const uint ErrorMoreData = 234;

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerEnumerate(
        IntPtr rootPowerKey,
        IntPtr schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        uint accessFlags,
        uint index,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    private static extern uint PowerReadFriendlyName(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        IntPtr powerSettingGuid,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public Guid? GetActivePowerPlanGuid()
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out ptr) == ErrorSuccess && ptr != IntPtr.Zero)
            {
                return Marshal.PtrToStructure<Guid>(ptr);
            }
        }
        catch { }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                try { _ = LocalFree(ptr); } catch { }
            }
        }
        return null;
    }

    public bool SetActivePowerPlan(Guid schemeGuid)
    {
        if (schemeGuid == Guid.Empty) return false;
        try
        {
            var g = schemeGuid;
            return PowerSetActiveScheme(IntPtr.Zero, ref g) == ErrorSuccess;
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<PowerPlanInfo> GetPowerPlans()
    {
        var results = new List<PowerPlanInfo>();
        var active = GetActivePowerPlanGuid();

        uint index = 0;
        IntPtr guidBuffer = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
        try
        {
            while (index < 64)
            {
                uint size = (uint)Marshal.SizeOf<Guid>();
                uint status = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, guidBuffer, ref size);
                if (status != ErrorSuccess) break;

                var guid = Marshal.PtrToStructure<Guid>(guidBuffer);
                var name = ReadFriendlyName(guid);
                results.Add(new PowerPlanInfo(guid, name, active.HasValue && active.Value == guid));
                index++;
            }
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(guidBuffer);
        }

        return results;
    }

    private static string ReadFriendlyName(Guid schemeGuid)
    {
        try
        {
            var g = schemeGuid;
            uint size = 0;
            uint res = PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
            if ((res == ErrorSuccess || res == ErrorMoreData) && size > 0 && size < 4096)
            {
                IntPtr buf = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, buf, ref size) == ErrorSuccess)
                    {
                        var bytes = new byte[size];
                        Marshal.Copy(buf, bytes, 0, (int)size);
                        return Encoding.Unicode.GetString(bytes).TrimEnd('\0');
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
        }
        catch { }

        return schemeGuid.ToString();
    }
}
