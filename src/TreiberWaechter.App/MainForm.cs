using System.Text.Json;
using TreiberWaechter.Core;

namespace TreiberWaechter.App;

/// <summary>Hauptfenster (F15): Geräteübersicht, Verlauf, Sicherungen, Einstellungen.</summary>
internal sealed class MainForm : Form
{
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Button _checkNow = new() { Text = "Jetzt prüfen", AutoSize = true, Anchor = AnchorStyles.Right };
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    // Fortschrittsbalken: läuft, solange der Dienst sucht oder installiert. Beim Installieren zeigt er den Anteil.
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Top, Height = 14, Visible = false, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30 };
    private readonly Label _activity = new() { Dock = DockStyle.Top, AutoSize = true, Visible = false, Padding = new Padding(10, 3, 8, 3) };
    // Rückmeldung nach jedem Lauf: abgeschlossen, installiert, fehlgeschlagen – bleibt stehen, bis man sie schließt.
    private readonly Panel _result = new() { Dock = DockStyle.Top, Visible = false, Padding = new Padding(10, 6, 8, 6) };
    // Textfeld statt Label: lange Ergebnislisten lassen sich rollen statt abgeschnitten zu werden.
    private readonly TextBox _resultText = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical, TabStop = false, WordWrap = true };
    private readonly Button _resultClose = new() { Text = "Schließen", AutoSize = true, Dock = DockStyle.Right };
    private DateTime _shownRunUtc = DateTime.MinValue;
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 10_000 };

    private readonly ListView _devices = NewList(("Gerät", 280), ("Art", 140), ("Installiert", 110), ("Datum", 85), ("Status", 140), ("Verfügbar", 110), ("Hinweis", 300));
    private readonly CheckBox _onlyAction = new() { Text = "Nur Geräte mit Handlungsbedarf", AutoSize = true, Checked = false };
    private readonly Button _install = new() { Text = "Jetzt installieren", AutoSize = true, Enabled = false };
    private readonly Button _installAll = new() { Text = "Alle installieren", AutoSize = true, Enabled = false };
    private readonly Button _excludeVersion = new() { Text = "Diese Version ausschließen", AutoSize = true, Enabled = false };
    private readonly Button _excludeDevice = new() { Text = "Gerät ausschließen", AutoSize = true, Enabled = false };

    private readonly Button _beta = new() { Text = "Beta-Treiber erlauben …", AutoSize = true, Enabled = false };
    private readonly Button _problemInfo = new() { Text = "Mehr zum Problem …", AutoSize = true, Enabled = false };

    private readonly ListView _history = NewList(("Zeit", 120), ("Art", 110), ("Gerät", 240), ("Alt", 100), ("Neu", 100), ("Quelle", 160), ("Meldung", 480));
    private readonly Button _export = new() { Text = "Verlauf und Geräteliste exportieren …", AutoSize = true };

    private readonly ListView _backups = NewList(("Gerät", 280), ("Gesicherte Version", 130), ("Datum", 85), ("Ersetzt durch", 130), ("Gesichert am", 130));
    private readonly Button _rollback = new() { Text = "Auf diese Version zurücksetzen", AutoSize = true, Enabled = false };

    private readonly SettingsPanel _settings = new() { Dock = DockStyle.Fill };

    private StatusDto? _lastStatus;
    private List<HistoryEntry> _lastHistory = [];

    public MainForm()
    {
        Text = Texts.ProductTitle;
        Icon = TrayIcon.AppIcon;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1200, 720);
        MinimumSize = new Size(800, 480);
        Font = new Font("Segoe UI", 9f);

        // Höhen aus der Schriftgröße, damit bei hoher Bildschirmskalierung nichts abgeschnitten wird.
        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Padding = new Padding(8, 6, 8, 6) };
        top.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _status.AutoSize = true;
        _status.Dock = DockStyle.None;
        _status.Anchor = AnchorStyles.Left;
        _progress.Height = Math.Max(14, Font.Height * 2 / 3);
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.Controls.Add(_status, 0, 0);
        top.Controls.Add(_checkNow, 1, 0);

        _tabs.TabPages.Add(Page("Geräte", _devices, _onlyAction, _install, _installAll, _excludeVersion, _excludeDevice, _beta, _problemInfo));
        _tabs.TabPages.Add(Page("Verlauf", _history, _export));
        _tabs.TabPages.Add(Page("Sicherungen", _backups, _rollback));
        var settingsPage = new TabPage("Einstellungen") { Padding = new Padding(8) };
        settingsPage.Controls.Add(_settings);
        _tabs.TabPages.Add(settingsPage);

        _result.Controls.Add(_resultText);
        _result.Controls.Add(_resultClose);
        _resultClose.Click += (_, _) => _result.Visible = false;

        Controls.Add(_tabs);
        Controls.Add(_result);
        Controls.Add(_activity);
        Controls.Add(_progress);
        Controls.Add(top);

        // Solange das Fenster offen ist, regelmäßig nachfragen; während der Dienst arbeitet, alle 2 Sekunden.
        _refresh.Tick += async (_, _) => { if (Visible && WindowState != FormWindowState.Minimized) await RefreshStatusAsync(); };
        VisibleChanged += (_, _) => _refresh.Enabled = Visible;

        _checkNow.Click += async (_, _) => await Run(ServiceClient.SendAsync(Commands.CheckNow));
        _onlyAction.CheckedChanged += (_, _) => FillDevices();
        _devices.SelectedIndexChanged += (_, _) => UpdateDeviceButtons();
        _install.Click += async (_, _) =>
        {
            if (Selected() is { OfferKey: { } key } d &&
                Confirm((d.State == DeviceState.Konflikt ? $"Version {d.Version} wurde nicht vom Treiber-Wächter eingerichtet. Tauscht Windows sie danach wieder, fragt der Treiber-Wächter erneut.\n\n" : "") +
                        (d.OfferProblem is { } p ? $"⚠ Zu dieser Version ist ein Problem bekannt:\n{p.Text}\n\n" : "") +
                        (d.OfferIsBeta ? "Das ist ein Beta-Treiber, also eine Vorabversion. Er kann Fehler haben, die es in der fertigen Version nicht gibt.\n\n" : "") +
                        $"„{d.OfferTitle}“ für {d.Name} jetzt installieren?\n\nVorher werden der bisherige Treiber und ein Wiederherstellungspunkt gesichert."))
                await Run(ServiceClient.SendAsync(Commands.Approve, key));
        };
        _installAll.Click += async (_, _) =>
        {
            var offers = OpenOffers();
            if (offers.Count == 0) return;
            var list = string.Join("\n", offers.Take(12).Select(d => $"• {d.Name}: {d.Version} → {d.OfferVersion}")) + (offers.Count > 12 ? $"\n… und {offers.Count - 12} weitere" : "");
            if (Confirm($"Alle {offers.Count} verfügbaren Updates jetzt installieren?\n\n{list}\n\nVorher werden die bisherigen Treiber und ein Wiederherstellungspunkt gesichert."))
                await Run(ServiceClient.SendAsync(Commands.ApproveAll, offers.Select(d => d.OfferKey!).Distinct().ToList()));
        };
        _excludeVersion.Click += async (_, _) =>
        {
            if (Selected() is { OfferKey: { } key } d)
                await Run(ServiceClient.SendAsync(Commands.ExcludeOffer, new ExcludeRequest(d.InstanceId, key)));
        };
        _beta.Click += async (_, _) =>
        {
            if (Selected() is not { } d) return;
            if (d.BetaAllowed
                ? Confirm($"Für {d.Name} keine Beta-Treiber mehr anbieten?\n\nEin schon installierter Beta-Treiber bleibt, bis es eine neuere fertige Version gibt. " +
                          "Zurück zur vorherigen Version geht es unter „Sicherungen“.")
                : Confirm($"Für {d.Name} auch Beta-Treiber anbieten?\n\nBeta-Treiber sind Vorabversionen des Herstellers. Sie beheben manchmal Fehler früher, können aber selbst welche haben. " +
                          "Sie werden nie von selbst installiert, du entscheidest jedes Mal.\n\nBisher gibt es Beta-Treiber nur für NVIDIA-Grafikkarten, und auch dort nicht immer."))
                await Run(ServiceClient.SendAsync(Commands.AllowBeta, new BetaRequest(d.InstanceId, !d.BetaAllowed)));
        };
        _problemInfo.Click += (_, _) =>
        {
            if (Selected() is { } d && (d.OfferProblem ?? d.InstalledProblem) is { } p && p.Url.StartsWith("https://", StringComparison.Ordinal))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(p.Url) { UseShellExecute = true });
        };
        _excludeDevice.Click += async (_, _) =>
        {
            if (Selected() is not { } d) return;
            var command = d.State == DeviceState.Ausgeschlossen ? Commands.RemoveExclusion : Commands.ExcludeDevice;
            await Run(ServiceClient.SendAsync(command, new ExcludeRequest(d.InstanceId, null)));
        };
        _export.Click += (_, _) => ExportHistory();
        // Doppelklick zeigt die ganze Meldung, auch wenn die Spalte zu schmal ist.
        _history.DoubleClick += (_, _) =>
        {
            if (_history.SelectedItems.Count == 1 && _history.SelectedItems[0].Tag is HistoryEntry e)
                MessageBox.Show(this, $"{(e.DeviceName.Length > 0 ? $"{e.DeviceName}\n{e.OldVersion} → {e.NewVersion}\n" : "")}{(e.Source is null ? "" : $"Quelle: {e.Source}\n")}\n{e.Message}".TrimStart(), $"{Texts.Kind(e.Kind)}, {Texts.DateTimeText(e.Time)}", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        _devices.DoubleClick += (_, _) =>
        {
            if (Selected() is { } d)
                MessageBox.Show(this, Texts.Details(d), Texts.State(d), MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        _backups.SelectedIndexChanged += (_, _) => _rollback.Enabled = _backups.SelectedItems.Count == 1;
        _rollback.Click += async (_, _) =>
        {
            if (_backups.SelectedItems.Count != 1 || _backups.SelectedItems[0].Tag is not BackupRecord b) return;
            if (!Confirm($"{b.DeviceName} auf Version {b.Version} vom {Texts.Date(b.Date)} zurücksetzen?\n\nDie neuere Version wird danach nicht wieder automatisch installiert."))
                return;
            await Run(ServiceClient.SendAsync(Commands.Rollback, b.BackupId, TimeSpan.FromMinutes(5)));
        };
        _settings.Saved += async () => await RefreshAllAsync();
        _tabs.SelectedIndexChanged += async (_, _) => await RefreshAllAsync();
    }

    public async Task RefreshAllAsync()
    {
        var response = await ServiceClient.SendAsync(Commands.Status);
        if (!response.Ok)
        {
            _status.Text = "⚠ " + response.Message;
            _status.ForeColor = Color.FromArgb(180, 30, 30);
            _checkNow.Enabled = false;
            return;
        }

        _lastStatus = response.Data!.Value.Deserialize<StatusDto>(Json.Compact)!;
        ShowStatus(_lastStatus);
        FillDevices();

        switch (_tabs.SelectedIndex)
        {
            case 1:
                _lastHistory = await ServiceClient.GetAsync<List<HistoryEntry>>(Commands.History, 1000) ?? [];
                FillHistory();
                break;
            case 2:
                FillBackups(await ServiceClient.GetAsync<List<BackupRecord>>(Commands.Backups) ?? []);
                break;
            case 3:
                if (!_settings.Loaded) await _settings.LoadAsync(_lastStatus.Devices.Select(d => d.DeviceClass));
                break;
        }
    }

    /// <summary>Nur Statuszeile, Fortschritt und Geräteliste auffrischen (für den Takt während eines Laufs).</summary>
    private async Task RefreshStatusAsync()
    {
        var response = await ServiceClient.SendAsync(Commands.Status, null, TimeSpan.FromSeconds(5));
        if (!response.Ok) return;
        var wasBusy = _lastStatus?.IsBusy == true;
        var before = _lastStatus?.Devices;
        _lastStatus = response.Data!.Value.Deserialize<StatusDto>(Json.Compact)!;
        ShowStatus(_lastStatus);
        // Kurz nach dem Start des Dienstes (z. B. nach einem Selbstupdate) kommt die Geräteliste erst mit einer späteren
        // Antwort. Nur bei Änderungen neu füllen, sonst springt die Liste beim Lesen an den Anfang.
        if (before is null || !before.SequenceEqual(_lastStatus.Devices)) FillDevices();
        else UpdateDeviceButtons();
        // Nach dem Ende eines Laufs alles neu laden, damit neue Versionen und der Verlauf sofort zu sehen sind.
        if (wasBusy && !_lastStatus.IsBusy) await RefreshAllAsync();
    }

    private void ShowStatus(StatusDto s)
    {
        _checkNow.Enabled = !s.IsBusy;
        _status.ForeColor = SystemColors.ControlText;
        _status.Text = StatusLine(s);

        _progress.Visible = s.IsBusy;
        if (s.IsBusy)
        {
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = Math.Clamp(s.ProgressPercent ?? 0, 0, 100);
        }
        ShowRunResult(s);
        _settings.ShowProgramUpdate(s);

        // Unter dem Balken: was gerade passiert, oder warum Installationen warten.
        var line = s.IsBusy ? s.Activity : s.InstallWaitReason is { } why
            ? $"⏸ Installation wartet: {why} Sie startet von selbst, sobald das vorbei ist."
            : null;
        _activity.Text = line ?? "";
        _activity.Visible = line is not null;
        _activity.ForeColor = s.IsBusy ? SystemColors.ControlText : Color.FromArgb(150, 90, 0);
        _refresh.Interval = s.IsBusy ? 2_000 : 10_000;
    }

    private void ShowRunResult(StatusDto s)
    {
        if (s.IsBusy) { _result.Visible = false; return; }
        if (s.LastRun is not { } run || run.FinishedUtc <= _shownRunUtc) return;
        var firstLook = _shownRunUtc == DateTime.MinValue;
        _shownRunUtc = run.FinishedUtc;
        // Beim Öffnen des Fensters nur frische Ergebnisse zeigen, keine von gestern.
        if (firstLook && run.FinishedUtc < DateTime.UtcNow.AddMinutes(-30)) return;

        var failedCount = run.Items.Count(i => i.Kind is HistoryKind.Fehlgeschlagen or HistoryKind.Abgelehnt or HistoryKind.Zurueckgesetzt);
        var okCount = run.Items.Count(i => i.Kind is HistoryKind.Installiert or HistoryKind.NeustartNoetig);
        var rebootCount = run.Items.Count(i => i.Kind is HistoryKind.NeustartNoetig);
        var time = run.FinishedUtc.ToLocalTime().ToString("HH:mm");
        var reboot = rebootCount > 0 ? $" {rebootCount} davon wirken erst nach einem Neustart." : "";
        var lines = new List<string>
        {
            failedCount > 0 && okCount > 0 ? $"⚠ Prüfung um {time} Uhr: {okCount} von {okCount + failedCount} Updates installiert, {failedCount} nicht.{reboot}"
            : failedCount > 0 ? $"⚠ Prüfung um {time} Uhr: {failedCount} Updates nicht installiert."
            : okCount > 0 ? $"✓ Prüfung um {time} Uhr: {(okCount == 1 ? "1 Update" : $"{okCount} Updates")} installiert.{reboot}"
            : $"✓ Prüfung um {time} Uhr abgeschlossen: {run.Summary}",
        };
        // Probleme zuerst, damit man sie nicht suchen muss.
        foreach (var i in run.Items.OrderBy(i => i.Kind is HistoryKind.Fehlgeschlagen or HistoryKind.Abgelehnt or HistoryKind.Zurueckgesetzt ? 0 : 1))
        {
            var versions = i.OldVersion is not null && i.NewVersion is not null ? $" ({i.OldVersion} → {i.NewVersion})" : "";
            lines.Add(i.Kind switch
            {
                HistoryKind.Installiert => $"   ✓ {i.DeviceName}{versions}: installiert.",
                HistoryKind.NeustartNoetig => $"   ↻ {i.DeviceName}{versions}: installiert, wirksam nach dem nächsten Neustart.",
                HistoryKind.Fehlgeschlagen or HistoryKind.Abgelehnt => $"   ✗ {(string.IsNullOrEmpty(i.DeviceName) ? "Installation" : i.DeviceName)}{versions}: {i.Message}",
                HistoryKind.Zurueckgesetzt => $"   ↩ {i.DeviceName}{versions}: {i.Message}",
                _ when i.Message.StartsWith("Nicht nötig", StringComparison.Ordinal) => $"   ℹ {i.DeviceName}{versions}: nicht nötig, Windows behält den vorhandenen Treiber.",
                _ => $"   ℹ {(string.IsNullOrEmpty(i.DeviceName) ? "Hinweis" : i.DeviceName)}{versions}: {i.Message}",
            });
        }
        _resultText.Text = string.Join(Environment.NewLine, lines);
        _result.Height = Math.Min(Font.Height * 10, 16 + lines.Count * (Font.Height + 2));
        // Rot nur, wenn nichts geklappt hat; gemischt gelb; alles gut grün.
        _result.BackColor = failedCount > 0 && okCount == 0 ? Color.FromArgb(253, 231, 231)
            : failedCount > 0 ? Color.FromArgb(255, 244, 214)
            : okCount > 0 ? Color.FromArgb(226, 245, 228) : Color.FromArgb(232, 240, 252);
        _resultText.BackColor = _result.BackColor;
        _result.Visible = true;
    }

    private static string StatusLine(StatusDto s)
    {
        var updates = s.Devices.Count(d => d.State is DeviceState.UpdateVerfuegbar or DeviceState.FreigabeNoetig);
        var problems = s.Devices.Count(d => d.State is DeviceState.Problem or DeviceState.KeinTreiber);
        var parts = new List<string> { $"{s.Devices.Count} Geräte" };
        if (updates > 0) parts.Add($"{updates} Updates verfügbar");
        if (problems > 0) parts.Add($"{problems} mit Problem");
        if (s.Devices.Count(d => d.State == DeviceState.Konflikt) is var conflicts and > 0) parts.Add($"{conflicts} mit Konflikt");
        if (s.Devices.Count(d => d.State == DeviceState.BekanntesProblem) is var known and > 0) parts.Add($"{known} mit bekanntem Problem");
        if (s.PendingReboots > 0) parts.Add("Neustart ausstehend");
        var check = s.IsBusy && s.Activity is { } a
            ? a
            : s.LastCheckUtc is null ? "Noch nicht geprüft." : $"Zuletzt geprüft {Texts.DateTimeText(s.LastCheckUtc)}: {s.LastCheckResult}";
        return string.Join(" · ", parts) + "   |   " + check;
    }

    private void FillDevices()
    {
        if (_lastStatus is null) return;
        var selected = Selected()?.InstanceId;
        _devices.BeginUpdate();
        _devices.Items.Clear();
        _devices.Groups.Clear();
        var shown = _lastStatus.Devices.Where(d => !_onlyAction.Checked || d.State is not (DeviceState.Aktuell or DeviceState.NurAnzeige or DeviceState.Ausgeschlossen));
        foreach (var group in shown.GroupBy(d => Texts.DeviceClass(d.DeviceClass)).OrderBy(g => g.Key))
        {
            var lvg = new ListViewGroup(group.Key) { CollapsedState = ListViewGroupCollapsedState.Expanded };
            _devices.Groups.Add(lvg);
            foreach (var d in group.OrderBy(d => d.Name))
            {
                var item = new ListViewItem([
                    d.Name,
                    Texts.DeviceClass(d.DeviceClass),
                    d.Version ?? "–",
                    Texts.Date(d.DriverDate),
                    Texts.State(d),
                    d.OfferIsBeta ? $"{d.OfferVersion} (Beta)" : d.OfferVersion ?? (d.OfferKey is null ? "" : "neuer"),
                    Texts.Note(d),
                ], lvg) { Tag = d, ForeColor = Texts.StateColor(d.State), UseItemStyleForSubItems = true, ToolTipText = Texts.Note(d) };
                _devices.Items.Add(item);
                if (d.InstanceId == selected) item.Selected = true;
            }
        }
        _devices.EndUpdate();
        FitColumns(_devices);
        UpdateDeviceButtons();
    }

    private void UpdateDeviceButtons()
    {
        var d = Selected();
        var busy = _lastStatus?.IsBusy == true;
        _install.Enabled = !busy && d is { OfferKey: not null } && d.State != DeviceState.Ausgeschlossen;
        _installAll.Enabled = !busy && OpenOffers().Count > 0;
        _installAll.Text = OpenOffers().Count is var n and > 0 ? $"Alle installieren ({n})" : "Alle installieren";
        _excludeVersion.Enabled = d is { OfferKey: not null };
        _excludeVersion.Text = d?.State == DeviceState.Konflikt ? "Installierte Version behalten" : "Diese Version ausschließen";
        _beta.Enabled = d is not null && d.State != DeviceState.NurAnzeige && d.State != DeviceState.Ausgeschlossen;
        _beta.Text = d?.BetaAllowed == true ? "Beta-Treiber nicht mehr anbieten" : "Beta-Treiber erlauben …";
        _problemInfo.Enabled = d is { OfferProblem: not null } or { InstalledProblem: not null };
        _excludeDevice.Enabled = d is not null && d.State != DeviceState.NurAnzeige;
        _excludeDevice.Text = d?.State == DeviceState.Ausgeschlossen ? "Ausschluss aufheben" : "Gerät ausschließen";
    }

    /// <summary>Alle angebotenen Updates, die man zusammen freigeben kann (nicht ausgeschlossen, keine Beta-Treiber).</summary>
    private List<DeviceStatusDto> OpenOffers() =>
        _lastStatus?.Devices.Where(d => d is { OfferKey: not null, OfferIsBeta: false } && d.State is DeviceState.UpdateVerfuegbar or DeviceState.Wartezeit or DeviceState.FreigabeNoetig).ToList() ?? [];

    private DeviceStatusDto? Selected() =>
        _devices.SelectedItems.Count == 1 ? _devices.SelectedItems[0].Tag as DeviceStatusDto : null;

    private void FillHistory()
    {
        _history.BeginUpdate();
        _history.Items.Clear();
        foreach (var e in _lastHistory)
        {
            _history.Items.Add(new ListViewItem([
                Texts.DateTimeText(e.Time), Texts.Kind(e.Kind), e.DeviceName, e.OldVersion ?? "", e.NewVersion ?? "", e.Source ?? "", e.Message,
            ])
            {
                Tag = e,
                ToolTipText = e.Message,
                ForeColor = e.Kind switch
                {
                    HistoryKind.Fehlgeschlagen or HistoryKind.Abgelehnt => Color.FromArgb(180, 30, 30),
                    HistoryKind.Zurueckgesetzt => Color.FromArgb(160, 90, 0),
                    HistoryKind.Installiert => Color.FromArgb(0, 120, 60),
                    _ => SystemColors.WindowText,
                },
            });
        }
        _history.EndUpdate();
        FitColumns(_history);
    }

    private void FillBackups(List<BackupRecord> backups)
    {
        _backups.BeginUpdate();
        _backups.Items.Clear();
        foreach (var b in backups)
        {
            _backups.Items.Add(new ListViewItem([
                b.DeviceName, b.Version ?? "", Texts.Date(b.Date), b.ReplacedByVersion ?? "", Texts.DateTimeText(b.CreatedAt),
            ]) { Tag = b });
        }
        _backups.EndUpdate();
        FitColumns(_backups);
        _rollback.Enabled = false;
    }

    private void ExportHistory()
    {
        using var dialog = new SaveFileDialog
        {
            FileName = $"Treiber-Verlauf-{DateTime.Now:yyyy-MM-dd}.csv",
            Filter = "CSV-Datei (für Excel)|*.csv",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var devices = _lastStatus?.Devices ?? [];
        File.WriteAllText(dialog.FileName, HistoryStore.ToCsv(_lastHistory), new System.Text.UTF8Encoding(true));
        var devicesFile = Path.Combine(Path.GetDirectoryName(dialog.FileName)!, Path.GetFileNameWithoutExtension(dialog.FileName) + "-Geraete.csv");
        File.WriteAllLines(devicesFile,
            new[] { "Gerät;Art;Hersteller;Version;Datum;Anbieter;Signatur;Hardware-ID;Status" }
                .Concat(devices.Select(d => string.Join(';', Clean(d.Name), Clean(Texts.DeviceClass(d.DeviceClass)), Clean(d.Manufacturer), Clean(d.Version),
                    Texts.Date(d.DriverDate), Clean(d.Provider), Texts.Signature(d), Clean(d.HardwareId), Texts.State(d.State)))),
            new System.Text.UTF8Encoding(true));
        MessageBox.Show(this, $"Gespeichert:\n{dialog.FileName}\n{devicesFile}", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);

        static string Clean(string? v) => (v ?? "").Replace(';', ',').TrimStart('=', '+', '-', '@');
    }

    private async Task Run(Task<PipeResponse> call)
    {
        UseWaitCursor = true;
        try
        {
            var response = await call;
            if (!response.Ok) MessageBox.Show(this, response.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            await RefreshAllAsync();
        }
        finally
        {
            UseWaitCursor = false;
        }
    }

    private bool Confirm(string text) =>
        MessageBox.Show(this, text, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

    /// <summary>
    /// Macht jede Spalte so breit, dass Überschrift und Inhalt ganz lesbar sind (auch bei hoher Bildschirmskalierung).
    /// Spalten werden nur breiter, nie schmaler, damit selbst gezogene Breiten bleiben.
    /// </summary>
    private static void FitColumns(ListView list)
    {
        if (list.Columns.Count == 0) return;
        var wanted = new int[list.Columns.Count];
        var known = list.Columns.Cast<ColumnHeader>().Select(c => Math.Max(c.Width, c.Tag is int t ? t : 0)).ToArray();
        list.AutoResizeColumns(ColumnHeaderAutoResizeStyle.HeaderSize);
        for (var i = 0; i < wanted.Length; i++) wanted[i] = list.Columns[i].Width;
        if (list.Items.Count > 0)
        {
            list.AutoResizeColumns(ColumnHeaderAutoResizeStyle.ColumnContent);
            for (var i = 0; i < wanted.Length; i++) wanted[i] = Math.Max(wanted[i], list.Columns[i].Width);
        }
        var pad = list.LogicalToDeviceUnits(16);
        for (var i = 0; i < wanted.Length; i++)
        {
            list.Columns[i].Width = Math.Max(wanted[i] + pad, known[i]);
            list.Columns[i].Tag = list.Columns[i].Width;
        }
    }

    private static ListView NewList(params (string Title, int Width)[] columns)
    {
        // Tooltips zeigen lange Hinweise ganz, wenn man mit der Maus darüberfährt.
        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, ShowItemToolTips = true };
        foreach (var (title, width) in columns) list.Columns.Add(title, list.LogicalToDeviceUnits(width));
        // Selbst gezogene Breiten merken, damit die Anpassung sie nicht zurücksetzt.
        list.ColumnWidthChanged += (_, e) => list.Columns[e.ColumnIndex].Tag = list.Columns[e.ColumnIndex].Width;
        return list;
    }

    private static TabPage Page(string title, Control main, params Control[] actions)
    {
        var page = new TabPage(title) { Padding = new Padding(8) };
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
        bar.Controls.AddRange(actions);
        page.Controls.Add(main);
        page.Controls.Add(bar);
        return page;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Schließen versteckt nur das Fenster; das Programm bleibt im Infobereich.
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            // Erst zurückkehren, damit das Fenster sofort verschwindet.
            BeginInvoke(MemoryRelease.Now);
        }
        base.OnFormClosing(e);
    }
}
