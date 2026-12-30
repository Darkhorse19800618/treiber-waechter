using System.Runtime.InteropServices;
using TreiberWaechter.Core;
using TreiberWaechter.Windows;

namespace TreiberWaechter.Dienst;

/// <summary>Weckt den Prüflauf, wenn er fällig ist oder von Hand angestoßen wird.</summary>
public sealed class CheckTrigger
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    private int _drivers, _program;

    public void Fire()
    {
        Interlocked.Exchange(ref _drivers, 1);
        Release();
    }

    /// <summary>Nur nach einer neuen Version des Treiber-Wächters suchen.</summary>
    public void FireProgramUpdate()
    {
        Interlocked.Exchange(ref _program, 1);
        Release();
    }

    private void Release()
    {
        try { _signal.Release(); } catch (SemaphoreFullException) { /* schon angestoßen */ }
    }

    /// <summary>Wartet und meldet, was von Hand angestoßen wurde.</summary>
    public async Task<(bool Drivers, bool Program)> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        await _signal.WaitAsync(timeout, ct);
        return (Interlocked.Exchange(ref _drivers, 0) == 1, Interlocked.Exchange(ref _program, 0) == 1);
    }
}

/// <summary>Zeitplan (F04): Prüfung nach Intervall, zusätzlich manuell auslösbar.</summary>
public sealed partial class SchedulerWorker(UpdateEngine engine, CheckTrigger trigger, SelfUpdater updater, ILogger<SchedulerWorker> logger) : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DeferredPollInterval = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            AppPaths.SecureDataRoot();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Zugriffsrechte des Datenordners konnten nicht gesetzt werden.");
        }

        await Safe(() => { updater.Reconcile(); return Task.CompletedTask; }, "Selbstaktualisierung auswerten");
        await Safe(() => engine.RefreshDevicesAsync(stoppingToken), "Geräte einlesen");
        await Safe(() => engine.VerifyPendingAsync(stoppingToken), "Kontrolle nach Neustart");
        ReleaseMemory();

        // Den Systemstart nicht ausbremsen. Ein Klick auf „Jetzt prüfen“ verkürzt die Wartezeit.
        var (manual, program) = await trigger.WaitAsync(StartupDelay, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = program;
            if (program) await Safe(() => updater.RunAsync(manual: true, stoppingToken), "Selbstaktualisierung");

            // Wartende Installationen (Akku, Vollbild, hohe Last) starten von selbst, sobald es wieder passt.
            var resume = engine.InstallsDeferred && engine.CanInstallNow();
            if (manual || resume || engine.IsCheckDue())
            {
                worked = true;
                await Safe(() => engine.RunCycleAsync(manual, stoppingToken), "Prüflauf");
            }

            // Nach einer Prüfung von Hand erst beim nächsten Takt, damit das Ergebnis im Fenster stehen bleibt.
            if (!manual && updater.IsDue())
            {
                worked = true;
                await Safe(() => updater.RunAsync(manual: false, stoppingToken), "Selbstaktualisierung");
            }

            // Eine Prüfung liest große Listen; danach den Speicher an Windows zurückgeben, statt ihn einen Tag lang zu halten.
            if (worked) ReleaseMemory();

            (manual, program) = await trigger.WaitAsync(engine.InstallsDeferred ? DeferredPollInterval : PollInterval, stoppingToken);
        }
    }

    private static void ReleaseMemory()
    {
        // Zweimal: Objekte mit Finalizer (COM, WMI, Netzwerk) werden erst nach dem ersten Durchgang frei.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        // Bis zur nächsten Prüfung vergehen Stunden: Was dafür geladen wurde, muss nicht so lange im RAM liegen.
        SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSize(nint process, nint minimum, nint maximum);

    private async Task Safe(Func<Task> action, string what)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Ein Fehler darf den Dienst nie beenden; der nächste Lauf versucht es erneut.
            logger.LogError(ex, "{What} fehlgeschlagen.", what);
            engine.History.Add(new HistoryEntry { Kind = HistoryKind.Hinweis, Message = $"{what} fehlgeschlagen: {ex.Message}" });
        }
    }
}
