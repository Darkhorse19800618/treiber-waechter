using System.Runtime.InteropServices;
using Microsoft.Win32;
using TreiberWaechter.Core;

namespace TreiberWaechter.App;

/// <summary>
/// Symbol im Infobereich. Meldet dem Dienst, ob gerade gespielt wird (F12), und zeigt
/// Windows-Benachrichtigungen bei Funden, Installationen und Fehlern (F14).
/// </summary>
internal sealed partial class TrayIcon : ApplicationContext
{
    public static readonly Icon AppIcon = SystemIcons.Shield;
    private const string RegistryKey = @"Software\TreiberWaechter";

    private readonly NotifyIcon _icon;
    private DateTime _lastRunUtc = DateTime.MinValue;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 60_000 };
    private readonly SynchronizationContext _ui;
    private MainForm? _form;
    private DateTime _lastSeenUtc;
    private bool _busy;

    public TrayIcon(bool showWindow)
    {
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Treiber-Wächter öffnen", null, (_, _) => ShowWindow());
        menu.Items.Add("Jetzt nach Treibern suchen", null, async (_, _) =>
        {
            var r = await ServiceClient.SendAsync(Commands.CheckNow);
            Notify(r.Ok ? "Die Suche läuft. Du wirst benachrichtigt, wenn etwas gefunden wird." : r.Message ?? "", r.Ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Infobereich-Symbol beenden", null, (_, _) => ExitThread());

        _icon = new NotifyIcon { Icon = AppIcon, Text = Texts.ProductTitle, ContextMenuStrip = menu, Visible = true };
        _icon.DoubleClick += (_, _) => ShowWindow();

        _lastSeenUtc = ReadLastSeen() ?? DateTime.UtcNow;
        _timer.Tick += async (_, _) =>
        {
            await TickAsync();
            if (_form is not { Visible: true }) MemoryRelease.IfDue();
        };
        _timer.Start();
        _ = TickAsync();

        ShowWindows10Notice();
        if (showWindow) ShowWindow();
    }

    public void ShowWindow()
    {
        _ui.Post(async _ =>
        {
            _form ??= new MainForm();
            _form.Show();
            if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
            _form.Activate();
            await _form.RefreshAllAsync();
        }, null);
    }

    private async Task TickAsync()
    {
        _busy = IsUserBusy();
        await ServiceClient.SendAsync(Commands.UserBusy, _busy, TimeSpan.FromSeconds(5));

        if (_form is { Visible: true }) await _form.RefreshAllAsync();

        // Eine manuelle Prüfung ohne Ergebnis bekommt trotzdem eine Rückmeldung, dass sie fertig ist.
        var status = await ServiceClient.GetAsync<StatusDto>(Commands.Status);
        if (status?.LastRun is { } run && run.FinishedUtc > _lastRunUtc)
        {
            var isNew = _lastRunUtc != DateTime.MinValue;
            _lastRunUtc = run.FinishedUtc;
            if (isNew && run.Manual && run.Items.Count == 0 && !_busy && _form is not { Visible: true })
                Notify($"Prüfung abgeschlossen: {run.Summary}", ToolTipIcon.Info);
        }

        var history = await ServiceClient.GetAsync<List<HistoryEntry>>(Commands.History, 50);
        if (history is null) return;
        var fresh = history.Where(h => h.Time > _lastSeenUtc).OrderBy(h => h.Time).ToList();
        if (fresh.Count == 0) return;
        // Beim Spielen oder im Vollbild keine Meldungen (F14); sie kommen danach.
        if (_busy) return;
        _lastSeenUtc = fresh[^1].Time;
        WriteLastSeen(_lastSeenUtc);

        var important = fresh.Where(h => h.Kind is HistoryKind.Installiert or HistoryKind.NeustartNoetig or HistoryKind.Fehlgeschlagen
            or HistoryKind.Abgelehnt or HistoryKind.Zurueckgesetzt or HistoryKind.Gefunden or HistoryKind.Zurueckgehalten || (h.Kind == HistoryKind.Hinweis && !string.IsNullOrEmpty(h.DeviceName))).ToList();
        if (important.Count == 0) return;
        if (important.Count == 1)
        {
            var e = important[0];
            Notify(string.IsNullOrWhiteSpace(e.DeviceName) ? e.Message : $"{e.DeviceName}: {e.Message}", e.Kind is HistoryKind.Fehlgeschlagen or HistoryKind.Abgelehnt or HistoryKind.Zurueckgesetzt ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
        else
        {
            var summary = string.Join(", ", important.GroupBy(e => Texts.Kind(e.Kind)).Select(g => $"{g.Count()}× {g.Key}"));
            Notify($"{summary}. Details im Verlauf.", important.Any(e => e.Kind is HistoryKind.Fehlgeschlagen or HistoryKind.Abgelehnt) ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
    }

    private void Notify(string text, ToolTipIcon icon)
    {
        _icon.BalloonTipTitle = "Treiber-Wächter";
        _icon.BalloonTipText = text.Length > 250 ? text[..247] + "…" : text;
        _icon.BalloonTipIcon = icon;
        _icon.ShowBalloonTip(10_000);
    }

    /// <summary>Lastenheft: Unter Windows 10 einmalig auf das Supportende hinweisen.</summary>
    private void ShowWindows10Notice()
    {
        if (Environment.OSVersion.Version.Build >= 22000) return;
        using var key = Registry.CurrentUser.CreateSubKey(RegistryKey);
        if (key.GetValue("Win10HinweisGezeigt") is not null) return;
        key.SetValue("Win10HinweisGezeigt", 1);
        MessageBox.Show(
            "Hinweis: Windows 10 erhält seit Oktober 2025 ohne kostenpflichtige Verlängerung keine Sicherheitsupdates mehr.\n\n" +
            "Treiber-Wächter funktioniert trotzdem. Für die Sicherheit deines PCs empfiehlt sich aber ein Umstieg auf Windows 11 oder die erweiterten Sicherheitsupdates (ESU).",
            "Treiber-Wächter", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static DateTime? ReadLastSeen()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryKey);
        return key?.GetValue("ZuletztGesehen") is long ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
    }

    private static void WriteLastSeen(DateTime utc)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RegistryKey);
        key.SetValue("ZuletztGesehen", utc.Ticks, RegistryValueKind.QWord);
    }

    /// <summary>Vollbild-Spiel, Präsentation oder „Nicht stören“ aktiv?</summary>
    private static bool IsUserBusy()
    {
        if (SHQueryUserNotificationState(out var state) != 0) return false;
        // 2 = Busy (Vollbild), 3 = Direct3D-Vollbild (Spiele), 4 = Präsentationsmodus, 7 = Ruhezeiten / App im Vollbild
        return state is 2 or 3 or 4 or 7;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int state);

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
        _form?.Dispose();
        base.ExitThreadCore();
    }
}
