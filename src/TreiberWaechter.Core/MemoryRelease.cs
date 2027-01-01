using System.Runtime.InteropServices;

namespace TreiberWaechter.Core;

/// <summary>
/// Gibt nicht mehr gebrauchten Speicher an Windows zurück (N07). .NET räumt von selbst erst auf, wenn viel zusammengekommen ist,
/// auf Prozessoren mit großem Cache sehr spät: Schon die regelmäßigen Statusabfragen ließen den Verbrauch sonst über die Grenze wachsen.
/// </summary>
public static class MemoryRelease
{
    private static readonly long Pause = (long)TimeSpan.FromMinutes(2).TotalMilliseconds;
    private static long _last = Environment.TickCount64;

    public static void Now()
    {
        Interlocked.Exchange(ref _last, Environment.TickCount64);
        // Zweimal: Objekte mit Finalizer (COM, WMI, Netzwerk) werden erst nach dem ersten Durchgang frei.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        // Was nur für die letzte Arbeit geladen wurde, muss nicht stundenlang im RAM liegen.
        if (OperatingSystem.IsWindows()) SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
    }

    /// <summary>Wie <see cref="Now"/>, aber höchstens alle zwei Minuten. Gleichzeitige Aufrufe räumen nur einmal auf.</summary>
    public static bool IfDue()
    {
        var last = Interlocked.Read(ref _last);
        var now = Environment.TickCount64;
        if (now - last < Pause || Interlocked.CompareExchange(ref _last, now, last) != last) return false;
        Now();
        return true;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int SetProcessWorkingSetSize(nint process, nint minimum, nint maximum);
}
