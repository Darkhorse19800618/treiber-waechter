namespace TreiberWaechter.Core;

/// <summary>
/// Der Kern des Programms. Ein Durchlauf folgt immer derselben Kette (Lastenheft Abschnitt 4):
/// erkennen, suchen, prüfen, sichern, installieren, kontrollieren.
/// Schlägt ein Schritt fehl, bleibt der alte Treiber aktiv oder wird zurückgeholt.
/// </summary>
public sealed class UpdateEngine
{
    public const int MaxAttemptsPerOffer = 3;
    public const int BackupsKeptPerDevice = 3;

    private readonly IDeviceInventory _inventory;
    private readonly IReadOnlyList<IDriverSource> _sources;
    private readonly IDriverBackup _backup;
    private readonly ISystemConditions _conditions;
    private readonly JsonFileStore<Settings> _settings;
    private readonly JsonFileStore<EngineState> _state;
    private readonly HistoryStore _history;
    private readonly TimeProvider _time;
    private readonly TimeSpan _verifyDelay;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile StatusDto _status = new();
    private volatile string? _activity;
    // Fortschritt der laufenden Installationen in Prozent (null = kein Fortschritt messbar).
    private volatile int _progress = -1;
    private int _itemIndex, _itemTotal;
    // Warum freigegebene oder fällige Installationen gerade warten (Akku, Vollbild …), sonst null.
    private volatile string? _deferredReason;
    private RunResultDto? _lastRun;

    public UpdateEngine(
        IDeviceInventory inventory,
        IEnumerable<IDriverSource> sources,
        IDriverBackup backup,
        ISystemConditions conditions,
        JsonFileStore<Settings> settings,
        JsonFileStore<EngineState> state,
        HistoryStore history,
        TimeProvider? time = null,
        TimeSpan? verifyDelay = null,
        Action<string>? log = null)
    {
        _inventory = inventory;
        _sources = sources.OrderBy(s => s.Rank).ToList();
        _backup = backup;
        _conditions = conditions;
        _settings = settings;
        _state = state;
        _history = history;
        _time = time ?? TimeProvider.System;
        _verifyDelay = verifyDelay ?? TimeSpan.FromSeconds(20);
        _log = log ?? (_ => { });
    }

    /// <summary>Testlauf: zeigt, was passieren würde, installiert aber nichts und ändert keinen Zustand.</summary>
    public bool DryRun { get; init; }

    public Settings Settings => _settings.Load().Normalized();
    public EngineState State => _state.Load();
    public HistoryStore History => _history;

    public StatusDto Status => _status with
    {
        IsBusy = _gate.CurrentCount == 0,
        Activity = _activity,
        ProgressPercent = _progress >= 0 ? _progress : null,
        InstallWaitReason = _deferredReason,
        LastRun = _lastRun,
        LastCheckUtc = State.LastCheckUtc,
        LastCheckResult = State.LastCheckResult,
        NextCheckUtc = NextCheckUtc(),
        PendingReboots = State.PendingVerifications.Count,
    };

    public DateTime NextCheckUtc() =>
        (State.LastCheckUtc ?? DateTime.MinValue).AddHours(Settings.CheckIntervalHours);

    public bool IsCheckDue() => _time.GetUtcNow().UtcDateTime >= NextCheckUtc();

    public void SaveSettings(Settings settings) => _settings.Save(settings.Normalized());

    /// <summary>Ein kompletter Prüf- und Installationsdurchlauf.</summary>
    public async Task<string> RunCycleAsync(bool manual, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        var lastBefore = _history.ReadLatest(1).FirstOrDefault();
        var summary = "Prüfung abgebrochen.";
        try
        {
            summary = await RunCycleCoreAsync(manual, ct);
            return summary;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            summary = $"Prüfung fehlgeschlagen: {ex.Message}";
            throw;
        }
        finally
        {
            RecordRun(lastBefore, manual, summary);
            _activity = null;
            _progress = -1;
            _gate.Release();
        }
    }

    /// <summary>
    /// Führt etwas aus, während garantiert kein Treiber installiert oder zurückgesetzt wird (Selbstaktualisierung).
    /// Der Rückruf meldet Tätigkeit und Fortschritt in Prozent an die Oberfläche.
    /// </summary>
    public async Task RunExclusiveAsync(Func<Action<string, int>, Task> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await action((text, percent) => { _activity = text; _progress = percent; });
        }
        finally
        {
            _activity = null;
            _progress = -1;
            _gate.Release();
        }
    }

    private static readonly HistoryKind[] RunResultKinds =
        [HistoryKind.Installiert, HistoryKind.NeustartNoetig, HistoryKind.Fehlgeschlagen, HistoryKind.Zurueckgesetzt, HistoryKind.Hinweis];

    private void RecordRun(HistoryEntry? lastBefore, bool manual, string summary)
    {
        // Alles, was seit dem letzten Eintrag vor diesem Lauf dazugekommen ist (neueste zuerst gelesen).
        var items = _history.ReadLatest(200).TakeWhile(h => h != lastBefore)
            .Where(h => RunResultKinds.Contains(h.Kind)).Reverse().ToList();
        _lastRun = new RunResultDto { FinishedUtc = _time.GetUtcNow().UtcDateTime, Manual = manual, Summary = summary, Items = items };
    }

    /// <summary>Es warten Installationen, weil der PC gerade nicht passt (Akku, Vollbild, hohe Last).</summary>
    public bool InstallsDeferred => _deferredReason is not null;

    /// <summary>Darf jetzt installiert werden? Damit startet der Dienst wartende Installationen von selbst.</summary>
    public bool CanInstallNow() => ConditionsGuard.CanInstall(_conditions.Read(), Settings).Allowed;

    private async Task<string> RunCycleCoreAsync(bool manual, CancellationToken ct)
    {
        var settings = Settings;
        var snapshot = _conditions.Read();
        var (canSearch, whyNot) = ConditionsGuard.CanSearch(snapshot, settings);
        if (!canSearch)
        {
            // Ohne Netz oder bei Akkumangel still warten (Lastenheft Abschnitt 3); kein Eintrag als Fehler.
            _log($"Prüfung verschoben: {whyNot}");
            return Finish($"Verschoben: {whyNot}", markChecked: false);
        }

        _progress = 2;
        Activity("Geräte werden erkannt …");
        var devices = await _inventory.GetDevicesAsync(ct);

        var offers = new List<DriverOffer>();
        var sourceIndex = 0;
        foreach (var source in _sources)
        {
            // Suchen: 5 bis 45 %, Installieren: 45 bis 100 %.
            _progress = 5 + 40 * sourceIndex++ / Math.Max(1, _sources.Count);
            Activity($"Suche bei {source.DisplayName} … (kann einige Minuten dauern)");
            try
            {
                offers.AddRange(await source.SearchAsync(devices, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log($"{source.DisplayName}: FEHLER, {ex.Message}");
                _history.Add(new HistoryEntry
                {
                    Kind = HistoryKind.Hinweis,
                    Source = source.DisplayName,
                    Message = $"Suche bei {source.DisplayName} nicht möglich: {ex.Message}",
                });
            }
        }

        _progress = 45;
        var state = State;
        var approved = state.ApprovedOffers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var now = _time.GetUtcNow().UtcDateTime;
        var plan = new List<(DeviceInfo Device, DriverOffer Offer, UpdateDecision Decision)>();
        var dtos = new List<DeviceStatusDto>();

        // Erstfund je Angebot merken; ab da läuft die Wartezeit. Alte Einträge nach 60 Tagen vergessen.
        var firstSeen = state.FirstSeenOffers.Where(kv => kv.Value > now.AddDays(-60))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var o in offers) firstSeen.TryAdd(o.Key, now);
        _state.Update(s => s with { FirstSeenOffers = firstSeen });

        foreach (var device in devices.OrderBy(d => d.DeviceClass).ThenBy(d => d.Name))
        {
            var usable = offers.Where(o => !settings.IsOfferExcluded(device.InstanceId, o)).ToList();
            var gaveUp = usable.Where(o => GaveUp(state, device, o)).ToList();
            var offer = UpdatePlanner.PickBest(device, usable.Except(gaveUp), RankOf);
            var decision = offer is null ? null : UpdatePlanner.Decide(device, offer, settings, now, approved, firstSeen.GetValueOrDefault(offer.Key));
            if (offer is not null && decision is not null) plan.Add((device, offer, decision));
            var dto = ToDto(device, offer, decision, settings);
            if (offer is null && dto.Note is null && UpdatePlanner.NewerButLessSpecific(device, offers) is { } blocked)
                dto = dto with
                {
                    Note = $"Version {blocked.DriverVersion} gefunden, aber Windows behält den installierten Treiber, weil er genauer zu diesem Gerät passt " +
                           $"(über {device.Driver?.MatchedHardwareId}). Eine Installation würde nichts ändern.",
                };
            if (offer is null && UpdatePlanner.PickBest(device, gaveUp, RankOf) is { } failedOffer)
                dto = dto with { Note = GaveUpNote(state, device, failedOffer) };
            dtos.Add(dto);
        }

        _status = _status with { Devices = dtos };

        var installed = 0;
        var failed = 0;
        var waiting = 0;
        var restorePointDone = false;
        var deferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        var doneInRun = new Dictionary<string, (string Name, bool Reboot)>(StringComparer.OrdinalIgnoreCase);
        _deferredReason = null;
        _itemIndex = 0;
        _itemTotal = Math.Max(1, plan.Count(p => p.Decision.Kind == DecisionKind.Installieren));

        if (DryRun)
        {
            foreach (var (device, offer, decision) in plan.Where(p => p.Decision.Kind != DecisionKind.Uebersprungen))
                _log($"[Testlauf] {device.Name}: {device.Driver?.Version ?? "kein Treiber"} -> {offer.DriverVersion} ({offer.Title}): {decision.Kind}, {decision.Reason}");
            return $"Testlauf: {plan.Count(p => p.Decision.Kind != DecisionKind.Uebersprungen)} Updates gefunden, nichts installiert.";
        }

        foreach (var (device, offer, decision) in plan)
        {
            ct.ThrowIfCancellationRequested();
            switch (decision.Kind)
            {
                case DecisionKind.Zurueckgehalten:
                case DecisionKind.FreigabeNoetig:
                case DecisionKind.NurMelden:
                    waiting++;
                    Announce(device, offer, decision);
                    continue;
                case DecisionKind.Installieren:
                    break;
                default:
                    continue;
            }

            if (GaveUp(State, device, offer))
                continue;
            // Schon installiert, wartet nur noch auf den Neustart.
            if (State.PendingVerifications.Any(p => p.OfferKey == offer.Key && Same(p.InstanceId, device.InstanceId)))
                continue;

            var (canInstall, reason) = ConditionsGuard.CanInstall(_conditions.Read(), settings);
            if (!canInstall)
            {
                _log($"Installation verschoben: {reason}");
                _deferredReason = reason;
                deferred.Add(device.InstanceId);
                waiting++;
                continue;
            }

            if (settings.RequireRestorePoint && !restorePointDone)
            {
                Activity("Wiederherstellungspunkt wird angelegt …");
                var (ok, message) = await _backup.EnsureRestorePointAsync("Treiber-Wächter: vor Treiber-Update", ct);
                if (!ok)
                {
                    _history.Add(new HistoryEntry
                    {
                        Kind = HistoryKind.Fehlgeschlagen,
                        Message = $"Keine Installation, weil kein Wiederherstellungspunkt angelegt werden konnte: {message}",
                    });
                    return Finish("Kein Wiederherstellungspunkt möglich, Installation abgebrochen.", markChecked: true);
                }
                restorePointDone = true;
            }

            // Ein Treiberpaket gilt oft für mehrere Geräte (zwei I2C-Controller, PCI und SMBUS …). pnputil richtet es
            // dann beim ersten Gerät für alle ein; beim zweiten noch einmal zu installieren, meldet Windows als Fehler.
            if (doneInRun.TryGetValue(offer.Key, out var first))
            {
                var current = (await _inventory.GetDevicesAsync(ct)).FirstOrDefault(d => Same(d.InstanceId, device.InstanceId));
                var sameVersion = current?.Driver?.Version is { } cv && DriverVersion.Parse(cv) is { } a && a == DriverVersion.Parse(offer.DriverVersion);
                if (sameVersion || first.Reboot)
                {
                    if (first.Reboot && !sameVersion)
                    {
                        _state.Update(s => s with { PendingVerifications = [.. s.PendingVerifications, Pending(device, offer, null)] });
                        _history.Add(Entry(HistoryKind.NeustartNoetig, device, offer,
                            $"Zusammen mit „{first.Name}“ installiert (dasselbe Treiberpaket). Wirksam nach dem nächsten Neustart."));
                    }
                    else
                    {
                        _history.Add(Entry(HistoryKind.Installiert, device, offer,
                            $"Zusammen mit „{first.Name}“ installiert (dasselbe Treiberpaket), Gerät arbeitet normal."));
                        ResetFailures(offer.Key, device.InstanceId);
                    }
                    installed++;
                    _itemIndex++;
                    continue;
                }
            }

            var source = _sources.First(s => s.Id == offer.SourceId);
            _lastNotApplicable = false;
            if (await InstallOneAsync(device, offer, source, ct))
            {
                installed++;
                var reboot = State.PendingVerifications.Any(p => p.OfferKey == offer.Key && Same(p.InstanceId, device.InstanceId));
                doneInRun.TryAdd(offer.Key, (device.Name, reboot));
            }
            else if (_lastNotApplicable) skipped++;
            else failed++;
            _itemIndex++;
        }

        if (deferred.Count > 0)
        {
            var note = $"Wartet: {_deferredReason} Die Installation startet von selbst, sobald das vorbei ist.";
            _status = _status with { Devices = _status.Devices.Select(d => deferred.Contains(d.InstanceId) ? d with { Note = note } : d).ToList() };
        }

        var summary = (installed, failed, waiting, skipped) switch
        {
            (0, 0, 0, 0) => "Alle Treiber sind aktuell.",
            (0, 0, 0, _) => $"Alle Treiber sind aktuell. {skipped} angebotene Updates braucht Windows nicht.",
            _ => string.Join(", ", new[]
            {
                installed > 0 ? $"{installed} installiert" : null,
                failed > 0 ? $"{failed} fehlgeschlagen" : null,
                skipped > 0 ? $"{skipped} nicht nötig" : null,
                waiting > 0 ? (_deferredReason is { } why ? $"{waiting} wartend ({why.TrimEnd('.')})" : $"{waiting} wartend") : null,
            }.Where(s => s is not null)) + ".",
        };

        if (installed > 0 || failed > 0 || skipped > 0) await RefreshDevicesAsync(ct);
        return Finish(summary, markChecked: true);
    }

    private async Task<bool> InstallOneAsync(DeviceInfo device, DriverOffer offer, IDriverSource source, CancellationToken ct)
    {
        var oldVersion = device.Driver?.Version;
        Activity($"{Step()}Sichere Treiber für {device.Name} …");
        Progress(0.1);

        BackupRecord? backup = null;
        if (device.Driver is not null)
        {
            backup = await _backup.BackupAsync(device, ct);
            if (backup is null)
            {
                RecordFailure(device, offer, "Der bisherige Treiber konnte nicht gesichert werden.", permanent: false);
                _history.Add(Entry(HistoryKind.Fehlgeschlagen, device, offer,
                    "Der bisherige Treiber konnte nicht gesichert werden. Ohne Sicherung wird nichts installiert."));
                return false;
            }
        }

        Activity($"{Step()}Installiere {offer.Title} … (der Bildschirm kann kurz flackern)");
        Progress(0.3);
        _log($"Installiere {offer.Title} für {device.Name} ({oldVersion} -> {offer.DriverVersion})");
        InstallOutcome outcome;
        try
        {
            outcome = await source.InstallAsync(offer, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcome = new InstallOutcome(InstallResult.Fehlgeschlagen, ex.Message);
        }

        // Angebot gilt als erledigt, Freigabe wird verbraucht.
        _state.Update(s => s with { ApprovedOffers = s.ApprovedOffers.Where(k => k != offer.Key).ToList() });

        if (outcome.Result == InstallResult.Fehlgeschlagen)
        {
            RecordFailure(device, offer, outcome.Message, outcome.NotApplicable);
            _lastNotApplicable = outcome.NotApplicable;
            // Behält Windows nur den besser passenden Treiber, ist nichts kaputt und nichts zu tun: kein roter Fehler.
            _history.Add(outcome.NotApplicable
                ? Entry(HistoryKind.Hinweis, device, offer, $"Nicht nötig: {outcome.Message} Der bisherige Treiber bleibt aktiv, es gibt nichts zu tun.")
                : Entry(HistoryKind.Fehlgeschlagen, device, offer, $"Installation fehlgeschlagen: {outcome.Message} Der bisherige Treiber bleibt aktiv."));
            // Auch nach einem Fehlschlag sicherstellen, dass das Gerät noch läuft.
            var now = (await _inventory.GetDevicesAsync(ct)).FirstOrDefault(d => Same(d.InstanceId, device.InstanceId));
            if (backup is not null && !device.HasProblem && now is { HasProblem: true })
            {
                var (ok, message) = await _backup.RestoreAsync(backup, ct);
                _history.Add(Entry(ok ? HistoryKind.Zurueckgesetzt : HistoryKind.Fehlgeschlagen, device, offer, ok
                    ? "Das Gerät lief nach dem Fehlschlag nicht mehr; der vorherige Treiber wurde wiederhergestellt."
                    : $"Das Gerät läuft nach dem Fehlschlag nicht mehr und das Zurücksetzen schlug fehl: {message}"));
            }
            DeleteUnusedBackup(backup);
            return false;
        }

        var after = (await _inventory.GetDevicesAsync(ct)).FirstOrDefault(d => Same(d.InstanceId, device.InstanceId));
        if (backup is not null)
        {
            backup = backup with
            {
                ReplacedByOfferKey = offer.Key,
                ReplacedByVersion = offer.DriverVersion,
                ReplacedByInfName = after?.Driver?.InfName,
            };
            AddBackup(backup);
        }

        var pending = Pending(device, offer, backup);
        if (outcome.Result == InstallResult.NeustartNoetig)
        {
            _state.Update(s => s with { PendingVerifications = [.. s.PendingVerifications, pending] });
            _history.Add(Entry(HistoryKind.NeustartNoetig, device, offer,
                "Installiert. Wirksam nach dem nächsten Neustart; danach wird das Gerät geprüft. Der Neustart wird nicht erzwungen."));
            return true;
        }

        Activity($"{Step()}Prüfe {device.Name} …");
        Progress(0.85);
        await Task.Delay(_verifyDelay, _time, ct);
        return await VerifyAsync(pending, ct);
    }

    /// <summary>
    /// Erfolgskontrolle (F09): Läuft das Gerät nach der Installation nicht mehr, wird automatisch zurückgesetzt.
    /// </summary>
    private async Task<bool> VerifyAsync(PendingVerification pending, CancellationToken ct)
    {
        var device = (await _inventory.GetDevicesAsync(ct)).FirstOrDefault(d => Same(d.InstanceId, pending.InstanceId));
        // Windows wechselt den Treiber manchmal erst nach einigen Sekunden; vor einem Urteil noch zweimal nachsehen.
        for (var retry = 0; retry < 2 && device is { HasProblem: false } && pending.OldVersion is not null &&
                            device.Driver?.Version == pending.OldVersion && pending.NewVersion != pending.OldVersion; retry++)
        {
            await Task.Delay(_verifyDelay, _time, ct);
            device = (await _inventory.GetDevicesAsync(ct)).FirstOrDefault(d => Same(d.InstanceId, pending.InstanceId));
        }
        if (device is null)
        {
            _history.Add(new HistoryEntry
            {
                Kind = HistoryKind.Hinweis,
                DeviceName = pending.DeviceName,
                InstanceId = pending.InstanceId,
                NewVersion = pending.NewVersion,
                Message = "Das Gerät ist gerade nicht angeschlossen und konnte nicht geprüft werden.",
            });
            return true;
        }

        // Installation „erfolgreich“, aber Windows hat den bisherigen Treiber behalten: nicht immer wieder versuchen.
        if (!device.HasProblem && pending.OldVersion is not null && device.Driver?.Version == pending.OldVersion && pending.NewVersion != pending.OldVersion)
        {
            ExcludeOffer(device, pending.OfferKey, pending.NewVersion, "Windows hat den bisherigen Treiber behalten.");
            _history.Add(new HistoryEntry
            {
                Kind = HistoryKind.Fehlgeschlagen,
                DeviceName = device.Name,
                InstanceId = device.InstanceId,
                OldVersion = pending.OldVersion,
                NewVersion = pending.NewVersion,
                Source = SourceName(pending.OfferKey),
                Message = "Windows hat den neuen Treiber nicht übernommen und den bisherigen behalten. Diese Version wird nicht erneut versucht. Details schreibt Testlauf.cmd in die Diagnose-Datei auf dem Desktop.",
            });
            return false;
        }

        var broken = pending.WasWorkingBefore && device.HasProblem;
        var unsigned = device.Driver is { IsSigned: false };
        if (!broken && !unsigned)
        {
            _history.Add(new HistoryEntry
            {
                Kind = HistoryKind.Installiert,
                DeviceName = device.Name,
                InstanceId = device.InstanceId,
                OldVersion = pending.OldVersion,
                NewVersion = device.Driver?.Version ?? pending.NewVersion,
                Source = SourceName(pending.OfferKey),
                Message = "Treiber installiert, Gerät arbeitet normal.",
            });
            ResetFailures(pending.OfferKey, device.InstanceId);
            return true;
        }

        var why = broken
            ? $"Das Gerät meldet nach dem Update einen Fehler (Code {device.ProblemCode})."
            : "Der installierte Treiber ist nicht gültig signiert.";
        var backup = State.Backups.FirstOrDefault(b => b.BackupId == pending.BackupId);
        ExcludeOffer(device, pending.OfferKey, pending.NewVersion, why);

        if (backup is null)
        {
            _history.Add(new HistoryEntry
            {
                Kind = HistoryKind.Fehlgeschlagen,
                DeviceName = device.Name,
                InstanceId = device.InstanceId,
                NewVersion = pending.NewVersion,
                Message = why + " Es gibt keine Sicherung, bitte im Geräte-Manager prüfen.",
            });
            return false;
        }

        Activity($"Setze {device.Name} zurück …");
        var (ok, message) = await _backup.RestoreAsync(backup, ct);
        if (ok && backup.ReplacedByInfName is { } newInf && !Same(newInf, Path.GetFileName(backup.InfPath)))
            _backup.TryRemovePackage(newInf);

        _history.Add(new HistoryEntry
        {
            Kind = ok ? HistoryKind.Zurueckgesetzt : HistoryKind.Fehlgeschlagen,
            DeviceName = device.Name,
            InstanceId = device.InstanceId,
            OldVersion = pending.NewVersion,
            NewVersion = backup.Version,
            Message = ok
                ? why + " Der vorherige Treiber wurde automatisch wiederhergestellt; diese Version wird nicht erneut installiert."
                : why + $" Zurücksetzen fehlgeschlagen: {message}",
        });
        return false;
    }

    /// <summary>Holt nach einem Neustart die ausstehenden Kontrollen nach.</summary>
    public async Task VerifyPendingAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var pending = State.PendingVerifications;
            if (pending.Count == 0) return;
            if (!WasRebootedSince(pending.Min(p => p.InstalledAt))) return;

            foreach (var p in pending)
            {
                await VerifyAsync(p, ct);
                _state.Update(s => s with { PendingVerifications = s.PendingVerifications.Where(x => x != p).ToList() });
            }
            await RefreshDevicesAsync(ct);
        }
        finally
        {
            _activity = null;
            _gate.Release();
        }
    }

    /// <summary>Wird vom Dienst gesetzt: Zeitpunkt des letzten Systemstarts.</summary>
    public Func<DateTime>? BootTimeUtc { get; set; }

    private bool WasRebootedSince(DateTime utc) => BootTimeUtc is null || BootTimeUtc() > utc;

    /// <summary>Manueller Rollback per Klick (F10).</summary>
    public async Task<(bool Ok, string Message)> RollbackAsync(string backupId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var backup = State.Backups.FirstOrDefault(b => b.BackupId == backupId);
            if (backup is null) return (false, "Diese Sicherung gibt es nicht mehr.");

            Activity($"Setze {backup.DeviceName} zurück …");
            var devices = await _inventory.GetDevicesAsync(ct);
            var current = devices.FirstOrDefault(d => Same(d.InstanceId, backup.InstanceId));
            var (ok, message) = await _backup.RestoreAsync(backup, ct);
            if (ok)
            {
                if (backup.ReplacedByOfferKey is { } key && current is not null)
                    ExcludeOffer(current, key, backup.ReplacedByVersion, "Vom Nutzer zurückgesetzt.");
                if (backup.ReplacedByInfName is { } newInf && !Same(newInf, Path.GetFileName(backup.InfPath)))
                    _backup.TryRemovePackage(newInf);
            }

            _history.Add(new HistoryEntry
            {
                Kind = ok ? HistoryKind.Zurueckgesetzt : HistoryKind.Fehlgeschlagen,
                DeviceName = backup.DeviceName,
                InstanceId = backup.InstanceId,
                OldVersion = current?.Driver?.Version,
                NewVersion = backup.Version,
                Message = ok ? "Vom Nutzer auf die gesicherte Version zurückgesetzt." : $"Zurücksetzen fehlgeschlagen: {message}",
            });
            await RefreshDevicesAsync(ct);
            return ok ? (true, $"{backup.DeviceName} wurde zurückgesetzt.") : (false, message);
        }
        finally
        {
            _activity = null;
            _gate.Release();
        }
    }

    public void Approve(string offerKey)
    {
        _state.Update(s => s with
        {
            ApprovedOffers = s.ApprovedOffers.Contains(offerKey) ? s.ApprovedOffers : [.. s.ApprovedOffers, offerKey],
        });
        // Wer selbst freigibt, darf es noch einmal versuchen; nur Pakete ohne passenden Treiber bleiben gesperrt.
        _state.Update(s =>
        {
            var retry = s.FailedAttempts.Where(kv => kv.Key.StartsWith(offerKey + "|", StringComparison.OrdinalIgnoreCase) && kv.Value <= MaxAttemptsPerOffer).Select(kv => kv.Key).ToHashSet();
            return s with
            {
                FailedAttempts = s.FailedAttempts.Where(kv => kv.Key != offerKey && !retry.Contains(kv.Key)).ToDictionary(),
                FailedReasons = s.FailedReasons.Where(kv => !retry.Contains(kv.Key)).ToDictionary(),
            };
        });
    }

    public void Exclude(string instanceId, string? offerKey)
    {
        var dto = _status.Devices.FirstOrDefault(d => Same(d.InstanceId, instanceId));
        var settings = Settings;
        if (settings.Exclusions.Any(e => Same(e.InstanceId, instanceId) && e.OfferKey == offerKey)) return;
        SaveSettings(settings with
        {
            Exclusions =
            [
                .. settings.Exclusions,
                new Exclusion
                {
                    InstanceId = instanceId,
                    DeviceName = dto?.Name ?? instanceId,
                    OfferKey = offerKey,
                    Version = offerKey is null ? null : dto?.OfferVersion,
                    Reason = "Vom Nutzer ausgeschlossen.",
                    CreatedAt = _time.GetUtcNow().UtcDateTime,
                },
            ],
        });
        RecomputeStates();
    }

    public void RemoveExclusion(string instanceId, string? offerKey)
    {
        var settings = Settings;
        SaveSettings(settings with
        {
            Exclusions = settings.Exclusions.Where(e => !(Same(e.InstanceId, instanceId) && e.OfferKey == offerKey)).ToList(),
        });
        RecomputeStates();
    }

    /// <summary>Liest die Geräte neu ein, ohne online zu suchen (z. B. beim Start des Dienstes).</summary>
    public async Task RefreshDevicesAsync(CancellationToken ct)
    {
        var devices = await _inventory.GetDevicesAsync(ct);
        var settings = Settings;
        var previous = _status.Devices.ToDictionary(d => d.InstanceId, StringComparer.OrdinalIgnoreCase);
        var dtos = devices.OrderBy(d => d.DeviceClass).ThenBy(d => d.Name).Select(d =>
        {
            var dto = ToDto(d, null, null, settings);
            // Bekannte Angebote behalten, solange der Treiber sich nicht geändert hat.
            if (previous.TryGetValue(d.InstanceId, out var old) && old.OfferKey is not null && old.Version == dto.Version && dto.State == DeviceState.Aktuell)
                dto = dto with { State = old.State, OfferKey = old.OfferKey, OfferTitle = old.OfferTitle, OfferVersion = old.OfferVersion, OfferDate = old.OfferDate, Note = old.Note };
            return dto;
        }).ToList();
        _status = _status with { Devices = dtos };
    }

    private void RecomputeStates()
    {
        var settings = Settings;
        _status = _status with
        {
            Devices = _status.Devices.Select(d => settings.IsDeviceExcluded(d.InstanceId)
                ? d with { State = DeviceState.Ausgeschlossen }
                : d.State == DeviceState.Ausgeschlossen ? d with { State = DeviceState.Aktuell } : d).ToList(),
        };
    }

    private void Announce(DeviceInfo device, DriverOffer offer, UpdateDecision decision)
    {
        if (State.AnnouncedOffers.Contains(offer.Key)) return;
        _history.Add(Entry(decision.Kind == DecisionKind.Zurueckgehalten ? HistoryKind.Zurueckgehalten : HistoryKind.Gefunden,
            device, offer, $"Neuer Treiber gefunden. {decision.Reason}"));
        _state.Update(s => s with { AnnouncedOffers = [.. s.AnnouncedOffers.TakeLast(499), offer.Key] });
    }

    private void ExcludeOffer(DeviceInfo device, string offerKey, string? version, string reason)
    {
        var settings = Settings;
        if (settings.Exclusions.Any(e => Same(e.InstanceId, device.InstanceId) && e.OfferKey == offerKey)) return;
        SaveSettings(settings with
        {
            Exclusions =
            [
                .. settings.Exclusions,
                new Exclusion
                {
                    InstanceId = device.InstanceId,
                    DeviceName = device.Name,
                    OfferKey = offerKey,
                    Version = version,
                    Reason = reason,
                    CreatedAt = _time.GetUtcNow().UtcDateTime,
                },
            ],
        });
        // Anzeige sofort anpassen, damit das Gerät nicht weiter „Update verfügbar“ zeigt.
        _status = _status with
        {
            Devices = _status.Devices.Select(d => Same(d.InstanceId, device.InstanceId) && d.OfferKey == offerKey
                ? d with { State = DeviceState.Aktuell, OfferKey = null, OfferTitle = null, OfferVersion = null, OfferDate = null, Note = $"Version {version} nicht übernommen: {reason}" }
                : d).ToList(),
        };
    }

    private void AddBackup(BackupRecord backup)
    {
        var removed = new List<BackupRecord>();
        _state.Update(s =>
        {
            var forDevice = s.Backups.Where(b => Same(b.InstanceId, backup.InstanceId)).OrderByDescending(b => b.CreatedAt).ToList();
            var tooOld = forDevice.Skip(BackupsKeptPerDevice - 1).ToHashSet();
            removed.AddRange(tooOld);
            return s with { Backups = [.. s.Backups.Where(b => !tooOld.Contains(b)), backup] };
        });
        foreach (var b in removed)
        {
            try { _backup.Delete(b); } catch (Exception ex) { _log($"Alte Sicherung nicht gelöscht: {ex.Message}"); }
        }
    }

    private void DeleteUnusedBackup(BackupRecord? backup)
    {
        if (backup is null) return;
        try { _backup.Delete(backup); } catch (Exception ex) { _log($"Sicherung nicht gelöscht: {ex.Message}"); }
    }

    private static string FailKey(DeviceInfo device, DriverOffer offer) => $"{offer.Key}|{device.InstanceId}";

    /// <summary>Lehnt Windows eine Version endgültig ab, gilt das für jede Quelle, die dieselbe Version anbietet.</summary>
    private static string VersionKey(DeviceInfo device, DriverOffer offer) =>
        $"version:{DriverVersion.Parse(offer.DriverVersion)?.ToString() ?? offer.DriverVersion}|{device.InstanceId}";

    private static bool GaveUp(EngineState state, DeviceInfo device, DriverOffer offer) =>
        state.FailedAttempts.GetValueOrDefault(FailKey(device, offer)) >= MaxAttemptsPerOffer ||
        RejectedVersionAtLeast(state, device, offer);

    /// <summary>Hat Windows schon diese oder eine höhere Version abgelehnt? Dann ist eine niedrigere erst recht nicht besser.</summary>
    private static bool RejectedVersionAtLeast(EngineState state, DeviceInfo device, DriverOffer offer)
    {
        var mine = DriverVersion.Parse(offer.DriverVersion);
        var suffix = "|" + device.InstanceId;
        foreach (var (key, count) in state.FailedAttempts)
        {
            if (count <= MaxAttemptsPerOffer || !key.StartsWith("version:", StringComparison.Ordinal) || !key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            var text = key["version:".Length..^suffix.Length];
            if (text == offer.DriverVersion || (mine is not null && DriverVersion.Parse(text) is { } rejected && rejected >= mine)) return true;
        }
        return false;
    }

    private static string GaveUpNote(EngineState state, DeviceInfo device, DriverOffer offer)
    {
        var reason = state.FailedReasons.GetValueOrDefault(FailKey(device, offer)) ?? state.FailedReasons.GetValueOrDefault(VersionKey(device, offer)) ?? "";
        var attempts = Math.Max(state.FailedAttempts.GetValueOrDefault(FailKey(device, offer)), state.FailedAttempts.GetValueOrDefault(VersionKey(device, offer)));
        return attempts > MaxAttemptsPerOffer
            ? $"Version {offer.DriverVersion} wird nicht installiert: {reason} Es wird nicht erneut versucht."
            : $"Version {offer.DriverVersion} nach {attempts} Fehlversuchen nicht mehr versucht: {reason}";
    }

    /// <summary>Fehlschlag je Gerät zählen; bei <paramref name="permanent"/> sofort aufgeben.</summary>
    private void RecordFailure(DeviceInfo device, DriverOffer offer, string reason, bool permanent)
    {
        var key = FailKey(device, offer);
        var versionKey = VersionKey(device, offer);
        _state.Update(s =>
        {
            var count = permanent ? MaxAttemptsPerOffer + 1 : s.FailedAttempts.GetValueOrDefault(key) + 1;
            var attempts = new Dictionary<string, int>(s.FailedAttempts) { [key] = count };
            var reasons = new Dictionary<string, string>(s.FailedReasons) { [key] = reason.Trim() };
            if (permanent) { attempts[versionKey] = count; reasons[versionKey] = reason.Trim(); }
            return s with { FailedAttempts = attempts, FailedReasons = reasons };
        });
        var state = State;
        var note = GaveUp(state, device, offer)
            ? GaveUpNote(state, device, offer)
            : $"Letzter Versuch fehlgeschlagen ({state.FailedAttempts[key]} von {MaxAttemptsPerOffer}): {reason.Trim()}";
        _status = _status with
        {
            Devices = _status.Devices.Select(d => Same(d.InstanceId, device.InstanceId)
                ? GaveUp(state, device, offer)
                    ? d with { State = DeviceState.Aktuell, OfferKey = null, OfferTitle = null, OfferVersion = null, OfferDate = null, Note = note }
                    : d with { Note = note }
                : d).ToList(),
        };
    }

    /// <summary>Fehlschläge eines Angebots vergessen (für alle Geräte oder nur eines).</summary>
    private void ResetFailures(string offerKey, string? instanceId = null)
    {
        bool Match(string k) => instanceId is null ? k == offerKey || k.StartsWith(offerKey + "|", StringComparison.OrdinalIgnoreCase)
                                                   : k.Equals($"{offerKey}|{instanceId}", StringComparison.OrdinalIgnoreCase);
        _state.Update(s => s with
        {
            FailedAttempts = s.FailedAttempts.Where(kv => !Match(kv.Key)).ToDictionary(),
            FailedReasons = s.FailedReasons.Where(kv => !Match(kv.Key)).ToDictionary(),
        });
    }

    private bool _lastNotApplicable;

    private string Finish(string result, bool markChecked)
    {
        _state.Update(s => s with
        {
            LastCheckUtc = markChecked ? _time.GetUtcNow().UtcDateTime : s.LastCheckUtc,
            LastCheckResult = result,
        });
        _log(result);
        return result;
    }

    private PendingVerification Pending(DeviceInfo device, DriverOffer offer, BackupRecord? backup) => new()
    {
        InstanceId = device.InstanceId,
        DeviceName = device.Name,
        OfferKey = offer.Key,
        NewVersion = offer.DriverVersion,
        OldVersion = device.Driver?.Version,
        BackupId = backup?.BackupId,
        WasWorkingBefore = !device.HasProblem,
        InstalledAt = _time.GetUtcNow().UtcDateTime,
    };

    private DeviceStatusDto ToDto(DeviceInfo d, DriverOffer? offer, UpdateDecision? decision, Settings settings) => new()
    {
        InstanceId = d.InstanceId,
        Name = d.Name,
        DeviceClass = d.DeviceClass,
        Manufacturer = d.Manufacturer,
        Version = d.Driver?.Version,
        DriverDate = d.Driver?.Date,
        Provider = d.Driver?.Provider,
        State = UpdatePlanner.StateFor(d, decision?.Kind == DecisionKind.Uebersprungen ? null : decision, settings),
        OfferKey = decision?.Kind == DecisionKind.Uebersprungen ? null : offer?.Key,
        OfferTitle = decision?.Kind == DecisionKind.Uebersprungen ? null : offer?.Title,
        OfferVersion = decision?.Kind == DecisionKind.Uebersprungen ? null : offer?.DriverVersion,
        OfferDate = decision?.Kind == DecisionKind.Uebersprungen ? null : offer?.DriverDate,
        Note = decision?.Kind == DecisionKind.Uebersprungen || decision is null ? (d.HasProblem ? ProblemCodes.Describe(d.ProblemCode) : null) : decision.Reason,
    };

    private HistoryEntry Entry(HistoryKind kind, DeviceInfo device, DriverOffer offer, string message) => new()
    {
        Time = _time.GetUtcNow().UtcDateTime,
        Kind = kind,
        DeviceName = device.Name,
        InstanceId = device.InstanceId,
        OldVersion = device.Driver?.Version,
        NewVersion = offer.DriverVersion,
        Source = SourceName(offer.Key),
        Message = message,
    };

    private string? SourceName(string offerKey)
    {
        var id = offerKey.Split(':', 2)[0];
        return _sources.FirstOrDefault(s => s.Id == id)?.DisplayName ?? id;
    }

    private int RankOf(string sourceId) => _sources.FirstOrDefault(s => s.Id == sourceId)?.Rank ?? int.MaxValue;

    private string Step() => _itemTotal > 1 ? $"Treiber {_itemIndex + 1} von {_itemTotal}: " : "";

    private void Progress(double phase) =>
        _progress = 45 + (int)Math.Round(55 * (Math.Min(_itemIndex, _itemTotal - 1) + phase) / _itemTotal);

    private void Activity(string text)
    {
        _activity = text;
        _log(text);
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
