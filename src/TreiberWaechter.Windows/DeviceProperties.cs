using System.Runtime.InteropServices;

namespace TreiberWaechter.Windows;

/// <summary>Liest Geräteeigenschaften direkt über cfgmgr32 (genauer als WMI).</summary>
internal static class DeviceProperties
{
    private const int CrSuccess = 0;
    private const uint DevpropTypeString = 0x12;

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid Fmtid;
        public uint Pid;
    }

    // DEVPKEY_Device_MatchingDeviceId: die Hardware- oder kompatible ID, über die Windows den Treiber zugeordnet hat.
    private static readonly DevPropKey MatchingDeviceId = new() { Fmtid = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), Pid = 8 };
    // DEVPKEY_Device_DriverVersion: die Version des Treibers, den das Gerät gerade benutzt (sofort aktuell, anders als WMI).
    private static readonly DevPropKey DriverVersionKey = new() { Fmtid = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), Pid = 3 };
    // DEVPKEY_Device_DriverInfPath: z. B. oem42.inf
    private static readonly DevPropKey DriverInfPathKey = new() { Fmtid = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), Pid = 5 };

    // DEVPKEY_Device_DriverDate: Datum aus DriverVer der INF (FILETIME).
    private static readonly DevPropKey DriverDateKey = new() { Fmtid = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), Pid = 2 };
    private const uint DevpropTypeFiletime = 0x10;

    public static string? DriverVersion(string instanceId) => Read(instanceId, DriverVersionKey);

    public static DateTime? DriverDate(string instanceId)
    {
        try
        {
            if (CM_Locate_DevNodeW(out var inst, instanceId, 0) != CrSuccess) return null;
            var key = DriverDateKey;
            uint size = 8;
            var buffer = new byte[8];
            if (CM_Get_DevNode_PropertyW(inst, ref key, out var type, buffer, ref size, 0) != CrSuccess || type != DevpropTypeFiletime || size != 8) return null;
            // Das Datum ist als Mitternacht UTC gespeichert; nur der Tag zählt.
            // Manche Treiber haben gar kein Datum gespeichert (0 = 01.01.1601, oder 01.01.1970); dann lieber kein Datum.
            var date = DateTime.FromFileTimeUtc(BitConverter.ToInt64(buffer, 0)).Date;
            return date.Year < 1990 ? null : date;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentOutOfRangeException) { return null; }
    }
    public static string? DriverInf(string instanceId) => Read(instanceId, DriverInfPathKey);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(uint devInst, ref DevPropKey key, out uint type, byte[]? buffer, ref uint size, uint flags);

    public static string? MatchingId(string instanceId) => Read(instanceId, MatchingDeviceId);

    private static string? Read(string instanceId, DevPropKey wanted)
    {
        try
        {
            if (CM_Locate_DevNodeW(out var inst, instanceId, 0) != CrSuccess) return null;
            var key = wanted;
            uint size = 0;
            CM_Get_DevNode_PropertyW(inst, ref key, out _, null, ref size, 0);
            if (size == 0 || size > 4096) return null;
            var buffer = new byte[size];
            if (CM_Get_DevNode_PropertyW(inst, ref key, out var type, buffer, ref size, 0) != CrSuccess || type != DevpropTypeString) return null;
            var text = System.Text.Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0').Trim();
            return text.Length > 0 ? text : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }
}
