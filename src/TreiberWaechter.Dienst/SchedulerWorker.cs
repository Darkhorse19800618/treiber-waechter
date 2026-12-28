using TreiberWaechter.Core;
using TreiberWaechter.Windows;

namespace TreiberWaechter.Dienst;

/// <summary>Weckt den Prüflauf, wenn er fällig ist oder von Hand angestoßen wird.</summary>
public sealed class CheckTrigger
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Fire()
    {
        try { _signal.Release(); } catch (SemaphoreFullException) { /* schon angestoßen */ }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}

/// <summary>Zeitplan (F04): Prüfung nach Intervall, zusätzlich manuell auslösbar.</summary>
public sealed class SchedulerWorker(UpdateEngine engine, CheckTrigger trigger, ILogger<SchedulerWorker> logger) : BackgroundService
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

        await Safe(() => engine.RefreshDevicesAsync(stoppingToken), "Geräte einlesen");
        await Safe(() => engine.VerifyPendingAsync(stoppingToken), "Kontrolle nach Neustart");

        // Den Systemstart nicht ausbremsen. Ein Klick auf „Jetzt prüfen“ verkürzt die Wartezeit.
        var manual = await trigger.WaitAsync(StartupDelay, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            // Wartende Installationen (Akku, Vollbild, hohe Last) starten von selbst, sobald es wieder passt.
            var resume = engine.InstallsDeferred && engine.CanInstallNow();
            if (manual || resume || engine.IsCheckDue())
                await Safe(() => engine.RunCycleAsync(manual, stoppingToken), "Prüflauf");

            manual = await trigger.WaitAsync(engine.InstallsDeferred ? DeferredPollInterval : PollInterval, stoppingToken);
        }
    }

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
