using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using TreiberWaechter.Core;
using TreiberWaechter.Windows;

namespace TreiberWaechter.Dienst;

/// <summary>
/// Hilfsprogramm der Selbstaktualisierung. Es läuft aus einer Kopie der neuen Version: Dienst anhalten, Programmordner
/// austauschen, Dienst starten und prüfen, ob er antwortet. Antwortet er nicht, kommt die alte Version zurück.
/// Aufruf: --programm-update &lt;Programmordner&gt; &lt;Version&gt; &lt;fenster|hintergrund&gt;
/// </summary>
internal static class ProgramSwap
{
    public const string Argument = "--programm-update";
    public const string UpdateSuffix = "-Update";
    public const string NewDir = "neu";
    public const string ServiceExe = "TreiberWaechter.Dienst.exe";
    public const string AppExe = "TreiberWaechter.exe";
    private const string ServiceName = "TreiberWaechter";

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 4) return 2;
        var (install, version, window) = (args[1], args[2], args[3] == "fenster");
        var fresh = Path.Combine(install + UpdateSuffix, NewDir);
        var old = Path.Combine(install + UpdateSuffix, "alt");
        var sessions = new HashSet<int>();
        var swapped = false;
        try
        {
            Log($"Wechsel auf {version} beginnt.");
            StopService();
            sessions = StopProcesses(install);
            await MoveAsync(install, old);
            try
            {
                await MoveAsync(fresh, install);
            }
            catch
            {
                await MoveAsync(old, install);
                throw;
            }
            swapped = true;
            StartService();
            if (!await AnswersAsync(version)) throw new InvalidOperationException("Die neue Version ist nicht gestartet.");
            UpdateAppsEntry(install, version);
            Log($"Version {version} läuft.");
        }
        catch (Exception ex)
        {
            Log($"Fehlgeschlagen: {ex}");
            // Vor dem Start der alten Version schreiben, denn sie wertet die Datei beim Start aus.
            try { File.WriteAllText(AppPaths.ProgramUpdateFailure, ex.Message); } catch (Exception e) { Log(e.Message); }
            try
            {
                if (swapped)
                {
                    StopService();
                    sessions.UnionWith(StopProcesses(install));
                    await MoveAsync(install, Path.Combine(install + UpdateSuffix, "defekt"));
                    await MoveAsync(old, install);
                    Log("Alte Version wiederhergestellt.");
                }
            }
            catch (Exception e) { Log($"Zurückwechseln fehlgeschlagen: {e}"); }
            try { StartService(); } catch (Exception e) { Log($"Dienst startet nicht: {e}"); }
        }

        foreach (var session in sessions)
        {
            try { UserSession.Start(session, Path.Combine(install, AppExe), window ? "" : "--hintergrund"); }
            catch (Exception ex) { Log($"Oberfläche in Sitzung {session} nicht gestartet: {ex.Message}"); }
        }
        return 0;
    }

    private static void StopService()
    {
        using var service = new ServiceController(ServiceName);
        if (service.Status == ServiceControllerStatus.Stopped) return;
        if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(90));
    }

    private static void StartService()
    {
        using var service = new ServiceController(ServiceName);
        if (service.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending) return;
        service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(90));
    }

    /// <summary>Beendet, was noch aus dem Programmordner läuft, und merkt sich, in welchen Sitzungen die Oberfläche offen war.</summary>
    private static HashSet<int> StopProcesses(string install)
    {
        var sessions = new HashSet<int>();
        foreach (var name in new[] { AppExe, ServiceExe })
        {
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name)))
            {
                using (process)
                {
                    try
                    {
                        if (!string.Equals(process.MainModule?.FileName, Path.Combine(install, name), StringComparison.OrdinalIgnoreCase)) continue;
                        if (name == AppExe) sessions.Add(process.SessionId);
                        // Der Dienst meldet „angehalten“ kurz vor dem Ende seines Prozesses.
                        if (name == ServiceExe && process.WaitForExit(15_000)) continue;
                        process.Kill();
                        process.WaitForExit(15_000);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* schon beendet */ }
                }
            }
        }
        return sessions;
    }

    /// <summary>Virenscanner halten Dateien manchmal kurz offen, deshalb mehrere Versuche.</summary>
    private static async Task MoveAsync(string from, string to)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 30)
            {
                await Task.Delay(1000);
            }
        }
    }

    /// <summary>Fragt den neuen Dienst nach seiner Version.</summary>
    private static async Task<bool> AnswersAsync(string version)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromMinutes(2))
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await using var pipe = new NamedPipeClientStream(".", PipeNames.Service, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(5000, timeout.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new PipeRequest(Commands.Status), Json.Compact) + "\n"), timeout.Token);
                var line = await reader.ReadLineAsync(timeout.Token);
                var response = line is null ? null : JsonSerializer.Deserialize<PipeResponse>(line, Json.Compact);
                if (response?.Data?.Deserialize<StatusDto>(Json.Compact)?.ServiceVersion == version) return true;
            }
            catch (Exception ex) when (ex is IOException or System.TimeoutException or OperationCanceledException or JsonException or UnauthorizedAccessException) { }
            await Task.Delay(1000);
        }
        return false;
    }

    /// <summary>Version und Deinstallation unter „Apps &amp; Features“. Bis 0.8.0 stand dort noch das PowerShell-Skript.</summary>
    private static void UpdateAppsEntry(string install, string version)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + ServiceName, writable: true);
        if (key is null) return;
        key.SetValue("DisplayVersion", version);
        var uninstaller = Path.Combine(install, "setup", "Deinstallieren.exe");
        if (!File.Exists(uninstaller)) return;
        key.SetValue("UninstallString", $"\"{uninstaller}\"");
        key.SetValue("QuietUninstallString", $"\"{uninstaller}\" /S");
    }

    private static void Log(string text)
    {
        try { File.AppendAllText(AppPaths.ProgramUpdateLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Startet die Oberfläche mit den Rechten des angemeldeten Nutzers, nicht mit denen des Dienstes.</summary>
internal static class UserSession
{
    private const uint CreateUnicodeEnvironment = 0x400;

    public static void Start(int session, string exe, string arguments)
    {
        if (!WTSQueryUserToken((uint)session, out var token)) throw new System.ComponentModel.Win32Exception();
        var environment = IntPtr.Zero;
        try
        {
            if (!CreateEnvironmentBlock(out environment, token, false)) throw new System.ComponentModel.Win32Exception();
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
            if (!CreateProcessAsUser(token, exe, new StringBuilder($"\"{exe}\" {arguments}".TrimEnd()), IntPtr.Zero, IntPtr.Zero, false,
                    CreateUnicodeEnvironment, environment, Path.GetDirectoryName(exe), ref startup, out var process))
                throw new System.ComponentModel.Win32Exception();
            CloseHandle(process.Process);
            CloseHandle(process.Thread);
        }
        finally
        {
            if (environment != IntPtr.Zero) DestroyEnvironmentBlock(environment);
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint session, out IntPtr token);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(IntPtr token, string application, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string? directory,
        ref StartupInfo startup, out ProcessInformation process);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
