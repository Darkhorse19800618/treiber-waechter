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
    // Zuletzt geladene bekannte Probleme; null = seit dem Start noch nicht gelesen.
    private IReadOnlyList<KnownProblem>? _problems;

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

    /// <summary>Bekannte Probleme von Treiberversionen (F19). Ohne Quelle gibt es keine Warnungen.</summary>
    public IKnownProblemSource? KnownProblems { get; init; }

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
        [HistoryKind.Installiert, HistoryKind.NeustartNoetig, HistoryKind.Fehlgeschlagen, HistoryKind.Abgelehnt, HistoryKind.Zurueckgesetzt, HistoryKind.Hinweis];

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

    private (bool Allowed, string Reason) CanInstallInRun(Settings settings, bool ignoreUserBusy)
    {
        var now = _conditions.Read();
        return ConditionsGuard.CanInstall(ignoreUserBusy ? now with { UserBusy = false } : now, settings);
    }

    private async Task<string> RunCycleCoreAsync(bool manual, CancellationToken ct)
    {
        var settings = Settings;
        var snapshot = _conditions.Read();
        // Wer selbst klickt, sitzt vor dem PC und will es jetzt. Windows meldet Vollbild auch ohne Spiel (z. B. bei Fernsteuerung).
        // Beginnt ein Spiel erst während des Laufs, wird trotzdem gewartet.
        var ignoreUserBusy = manual && snapshot.UserBusy;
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

        // Vor der Suche, weil die Liste auch gesperrte Quellen nennt.
        await LoadProblemsAsync(ct);
        var offers = new List<DriverOffer>();
        _searched.Clear();
        var sourceIndex = 0;
        foreach (var source in _sources)
        {
            // Suchen: 5 bis 45 %, Installieren: 45 bis 100 %.
            _progress = 5 + 40 * sourceIndex++ / Math.Max(1, _sources.Count);
            if (KnownProblems?.BlockedSources.Contains(source.Id, StringComparer.OrdinalIgnoreCase) == true)
            {
                _searched.Add($"{source.DisplayName}: zurzeit gesperrt");
                continue;
            }
            Activity($"Suche bei {source.DisplayName} … (kann einige Minuten dauern)");
            try
            {
                var found = await source.SearchAsync(devices, ct);
                offers.AddRange(found);
                // Kataloge anderer PC-Hersteller und die Beta-Liste ohne Erlaubnis wurden gar nicht gefragt und stehen nicht im Verlauf.
                if (found.Count > 0 || !(source.IsPcManufacturer || source.Id.EndsWith("-beta", StringComparison.Ordinal))) _searched.Add($"{source.DisplayName}: {found.Count} passende Einträge");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log($"{source.DisplayName}: FEHLER, {ex.Message}");
                _searched.Add($"{source.DisplayName}: nicht erreichbar");
                _history.Add(new HistoryEntry
                {
                    Kind = HistoryKind.Hinweis,
                    Source = source.DisplayName,
                    Message = $"Suche bei {source.DisplayName} nicht möglich: {ex.Message}",
                });
            }
        }

        // Ein Paket gilt oft für mehrere Geräte und wird für alle auf einmal eingerichtet. Deshalb zählt ein Problem für das ganze Angebot.
        var offerProblems = new Dictionary<string, ProblemNotice>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in offers)
            if (devices.Where(d => d.Matches(o.HardwareId)).Select(d => ProblemOf(d, o.DriverVersion)).FirstOrDefault(p => p is not null) is { } notice)
                offerProblems.TryAdd(o.Key, notice);

        _progress = 45;
        var conflicts = DetectExternalChanges(devices);
        var state = State;
        var approved = state.ApprovedOffers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Eine Freigabe von vor der Warnung zählt nicht: Wer freigibt, muss das Problem gesehen haben.
        approved.RemoveWhere(k => offerProblems.TryGetValue(k, out var p) && !state.AcknowledgedProblems.Contains($"{k}|{p.Id}"));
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
            // Beta-Treiber gibt es nur für Geräte, bei denen der Nutzer sie erlaubt hat (F18).
            var allowed = offers.Where(o => !o.IsBeta || settings.IsBetaAllowed(device.InstanceId)).ToList();
            if (settings.PreferPcManufacturer && allowed.Any(o => IsFromPcManufacturer(o) && device.Matches(o.HardwareId)))
                allowed = allowed.Where(o => o.IsBeta || IsFromPcManufacturer(o)).ToList();
            var usable = allowed.Where(o => !settings.IsOfferExcluded(device.InstanceId, o)).ToList();
            var gaveUp = usable.Where(o => GaveUp(state, device, o)).ToList();
            var candidates = usable.Except(gaveUp).ToList();
            // Lieber eine etwas ältere Version ohne bekanntes Problem als die neueste mit einem. Fertige Versionen gehen vor,
            // damit eine erlaubte Beta das Gerät nie von den normalen Updates abschneidet.
            DriverOffer? Best(bool beta, bool problem) =>
                UpdatePlanner.PickBest(device, candidates.Where(o => o.IsBeta == beta && offerProblems.ContainsKey(o.Key) == problem), RankOf);
            var beta = Best(beta: true, problem: false);
            var offer = Best(beta: false, problem: false) ?? beta ?? Best(beta: false, problem: true) ?? Best(beta: true, problem: true);
            var decision = offer is null ? null : UpdatePlanner.Decide(device, offer, settings, now, approved, firstSeen.GetValueOrDefault(offer.Key));
            if (decision is { Kind: not DecisionKind.Uebersprungen } && !approved.Contains(offer!.Key) && offerProblems.ContainsKey(offer.Key))
                decision = new(DecisionKind.BekanntesProblem,
                    "Wird nicht automatisch installiert. Bitte entscheiden: „Jetzt installieren“ oder „Diese Version ausschließen“.");
            // Nie von selbst zurückwechseln, sonst tauschen Windows Update und Treiber-Wächter endlos hin und her.
            if (decision is { Kind: not DecisionKind.Uebersprungen } && !approved.Contains(offer!.Key) &&
                conflicts.TryGetValue(device.InstanceId, out var conflict))
                decision = new(DecisionKind.Konflikt, conflict.ConflictNote ?? "");
            if (offer is not null && decision is not null) plan.Add((device, offer, decision));
            var dto = ToDto(device, offer, decision, settings);
            if (dto.OfferKey is { } shown) dto = dto with { OfferProblem = offerProblems.GetValueOrDefault(shown) };
            if (dto.OfferKey is not null && offer is { IsBeta: false } && beta is not null && DriverVersion.Parse(beta.DriverVersion) > DriverVersion.Parse(offer.DriverVersion))
                dto = dto with { Note = $"{dto.Note} Danach wird die Beta-Version {beta.DriverVersion} angeboten.".TrimStart() };
            AnnounceInstalledProblem(dto, settings);
            if (offer is null && dto.Note is null && UpdatePlanner.NewerButLessSpecific(device, allowed) is { } blocked)
                dto = dto with
                {
                    Note = $"Version {blocked.DriverVersion} gefunden, aber Windows behält den installierten Treiber, weil er genauer zu diesem Gerät passt " +
                           $"(über {device.Driver?.MatchedHardwareId}). Eine Installation würde nichts ändern.",
                };
            if (offer is null && UpdatePlanner.PickBest(device, gaveUp, RankOf) is { } failedOffer)
                dto = dto with { Note = GaveUpNote(state, device, failedOffer) };
            // Der Konflikt bleibt sichtbar, auch wenn die Quelle die Version gerade nicht liefert.
            if (offer is null && dto.State == DeviceState.Aktuell && conflicts.TryGetValue(device.InstanceId, out var open))
                dto = ShowConflict(device, dto, open) with { Note = open.ConflictNote + " (Die neuere Version war bei dieser Prüfung nicht verfügbar.)" };
            dtos.Add(dto);
        }

        _status = _status with { Devices = dtos };

        var installed = 0;
        var failed = 0;
        var waiting = 0;
        var undecided = 0;
        var problematic = 0;
        var changedMeanwhile = false;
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

        foreach (var (found, offer, decision) in plan)
        {
            var device = found;
            ct.ThrowIfCancellationRequested();
            switch (decision.Kind)
            {
                case DecisionKind.Zurueckgehalten:
                case DecisionKind.FreigabeNoetig:
                case DecisionKind.NurMelden:
                    waiting++;
                    Announce(device, offer, decision);
                    continue;
                case DecisionKind.Konflikt:
                    undecided++;
                    continue;
                case DecisionKind.BekanntesProblem:
                    problematic++;
                    AnnounceOfferProblem(device, offer, offerProblems[offer.Key], decision);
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

            var (canInstall, reason) = CanInstallInRun(settings, ignoreUserBusy);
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
                        RememberInstalled(current!, offer.Key);
                    }
                    installed++;
                    _itemIndex++;
                    continue;
                }
            }

            // Die Suche dauert Minuten. Hat Windows Update den Treiber inzwischen gewechselt, zählt der neue Stand.
            var devicesNow = await _inventory.GetDevicesAsync(ct);
            if (devicesNow.FirstOrDefault(d => Same(d.InstanceId, device.InstanceId)) is { } latest &&
                !DriverConflicts.SameVersion(latest.Driver?.Version, device.Driver?.Version))
            {
                if (!DriverVersion.IsNewer(offer, latest.Driver) || UpdatePlanner.InstalledMatchesMoreSpecifically(latest, offer))
                {
                    _history.Add(Entry(HistoryKind.Hinweis, device, offer,
                        $"Nicht nötig: Während der Prüfung wurde schon Version {latest.Driver?.Version} eingerichtet. Es gibt nichts zu tun."));
                    skipped++;
                    _itemIndex++;
                    continue;
                }
                changedMeanwhile = true;
                if (!approved.Contains(offer.Key) && DetectExternalChanges(devicesNow, ownChanges: true).ContainsKey(device.InstanceId))
                {
                    undecided++;
                    _itemIndex++;
                    continue;
                }
                device = latest;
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

        var summary = (installed, failed, waiting + undecided + problematic, skipped) switch
        {
            (0, 0, 0, 0) => "Alle Treiber sind aktuell.",
            (0, 0, 0, _) => $"Alle Treiber sind aktuell. {skipped} angebotene Updates braucht Windows nicht.",
            _ => string.Join(", ", new[]
            {
                installed > 0 ? $"{installed} installiert" : null,
                failed > 0 ? $"{failed} fehlgeschlagen" : null,
                skipped > 0 ? $"{skipped} nicht nötig" : null,
                waiting > 0 ? (_deferredReason is { } why ? $"{waiting} wartend ({why.TrimEnd('.')})" : $"{waiting} wartend") : null,
                undecided > 0 ? $"{undecided} mit Konflikt, bitte entscheiden" : null,
                problematic > 0 ? $"{problematic} mit bekanntem Problem, bitte entscheiden" : null,
            }.Where(s => s is not null)) + ".",
        };

        if (installed > 0 || failed > 0 || skipped > 0 || changedMeanwhile) await RefreshDevicesAsync(ct, ownChanges: true);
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
        // Vor dem Eingriff festhalten: Nach einem Stromausfall weiß der Dienst sonst weder von der Installation noch von der Sicherung.
        _state.Update(s => s with { Running = new RunningInstall(Pending(device, offer, backup), backup) });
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
                : outcome.Rejected
                ? Entry(HistoryKind.Abgelehnt, device, offer, $"Paket abgelehnt: {outcome.Message} Der bisherige Treiber bleibt aktiv, es gibt nichts zu tun.")
                : Entry(HistoryKind.Fehlgeschlagen, device, offer, $"Installation fehlgeschlagen: {outcome.Message} Der bisherige Treiber bleibt aktiv. " +
                    (GaveUp(State, device, offer)
                        ? "Diese Version wird nicht weiter versucht; spätere Versionen kommen wieder von selbst."
                        : "Du musst nichts tun, der nächste Versuch folgt bei der nächsten Prüfung.")));
            // Auch nach einem Fehlschlag sicherstellen, dass das Gerät noch läuft.
            var now = (await _inventory.GetDevicesAsync(ct)).FirstOrDefault(d => Same(d.InstanceId, device.InstanceId));
            if (backup is not null && !device.HasProblem && now is { HasProblem: true })
            {
                var (ok, message) = await _backup.RestoreAsync(backup, ct);
                _history.Add(Entry(ok ? HistoryKind.Zurueckgesetzt : HistoryKind.Fehlgeschlagen, device, offer, ok
                    ? "Das Gerät lief nach dem Fehlschlag nicht mehr; der vorherige Treiber wurde wiederhergestellt."
                    : $"Das Gerät läuft nach dem Fehlschlag nicht mehr und das Zurücksetzen schlug fehl: {message}"));
            }
            _state.Update(s => s with { Running = null });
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
            _state.Update(s => s with { PendingVerifications = [.. s.PendingVerifications, pending], Running = null });
            _history.Add(Entry(HistoryKind.NeustartNoetig, device, offer,
                "Installiert. Wirksam nach dem nächsten Neustart; danach wird das Gerät geprüft. Der Neustart wird nicht erzwungen."));
            return true;
        }

        Activity($"{Step()}Prüfe {device.Name} …");
        Progress(0.85);
        await Task.Delay(_verifyDelay, _time, ct);
        var verified = await VerifyAsync(pending, ct);
        _state.Update(s => s with { Running = null });
        return verified;
    }

    /// <summary>
    /// Eine Installation wurde durch Stromausfall, Absturz oder Herunterfahren unterbrochen (N05): nachsehen, was davon
    /// angekommen ist, und das Gerät bei einem Fehler auf den gesicherten Treiber zurücksetzen.
    /// </summary>
    private async Task RecoverInterruptedAsync(CancellationToken ct)
    {
        if (State.Running is not { } running) return;
        var check = running.Check;
        var device = (await _inventory.GetDevicesAsync(ct)).FirstOrDefault(d => Same(d.InstanceId, check.InstanceId));
        var unchanged = device is not null && DriverConflicts.SameVersion(device.Driver?.Version, check.OldVersion);
        if (unchanged && !(check.WasWorkingBefore && device!.HasProblem))
        {
            _history.Add(new HistoryEntry
            {
                Time = _time.GetUtcNow().UtcDateTime,
                Kind = HistoryKind.Hinweis,
                DeviceName = check.DeviceName,
                InstanceId = check.InstanceId,
                OldVersion = check.OldVersion,
                NewVersion = check.NewVersion,
                Source = SourceName(check.OfferKey),
                Message = "Die Installation wurde unterbrochen, zum Beispiel durch einen Stromausfall. Der bisherige Treiber ist unverändert aktiv, es gibt nichts zu tun.",
            });
            if (State.Backups.All(b => b.BackupId != running.Backup?.BackupId)) DeleteUnusedBackup(running.Backup);
        }
        else
        {
            if (running.Backup is { } backup && State.Backups.All(b => b.BackupId != backup.BackupId))
                AddBackup(backup with
                {
                    ReplacedByOfferKey = check.OfferKey,
                    ReplacedByVersion = check.NewVersion,
                    ReplacedByInfName = unchanged ? null : device?.Driver?.InfName,
                });
            await VerifyAsync(check, ct);
        }
        _state.Update(s => s with { Running = null });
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
            RememberInstalled(device, pending.OfferKey);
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
            var interrupted = State.Running is not null;
            await RecoverInterruptedAsync(ct);
            if (interrupted) await RefreshDevicesAsync(ct, ownChanges: true);
            var pending = State.PendingVerifications;
            if (pending.Count == 0) return;
            if (!WasRebootedSince(pending.Min(p => p.InstalledAt))) return;

            foreach (var p in pending)
            {
                await VerifyAsync(p, ct);
                _state.Update(s => s with { PendingVerifications = s.PendingVerifications.Where(x => x != p).ToList() });
            }
            await RefreshDevicesAsync(ct, ownChanges: true);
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
                ForgetInstalled(backup.InstanceId);
                // Die Kontrolle nach dem Neustart gälte einer Version, die gar nicht mehr installiert ist.
                _state.Update(s => s with { PendingVerifications = s.PendingVerifications.Where(p => !Same(p.InstanceId, backup.InstanceId)).ToList() });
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

    /// <param name="despiteProblem">Der Nutzer hat genau dieses Angebot gewählt und dabei die Warnung gesehen (nicht „Alle installieren“).</param>
    public void Approve(string offerKey, bool despiteProblem = false)
    {
        if (_status.Devices.FirstOrDefault(d => Same(d.OfferKey, offerKey) && d.OfferProblem is not null)?.OfferProblem is { } problem)
        {
            if (!despiteProblem) return; // „Alle installieren“
            var known = $"{offerKey}|{problem.Id}";
            _state.Update(s => s with { AcknowledgedProblems = [.. s.AcknowledgedProblems.Where(k => k != known).TakeLast(199), known] });
        }
        // Auch Beta-Treiber nur einzeln, nie über „Alle installieren“.
        if (!despiteProblem && _status.Devices.Any(d => Same(d.OfferKey, offerKey) && d.OfferIsBeta)) return;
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
        if (offerKey is not null)
        {
            // Bei einem Konflikt heißt das: Die Version von Windows bleibt.
            ForgetInstalled(instanceId);
            _status = _status with
            {
                Devices = _status.Devices.Select(d => Same(d.InstanceId, instanceId) && d.OfferKey == offerKey
                    ? d with
                    {
                        State = d.State is DeviceState.Problem or DeviceState.KeinTreiber ? d.State : DeviceState.Aktuell,
                        OfferKey = null, OfferTitle = null, OfferVersion = null, OfferDate = null, OfferIsBeta = false, OfferProblem = null,
                        Note = $"Version {d.OfferVersion} ausgeschlossen, der installierte Treiber bleibt.",
                    }
                    : d).ToList(),
            };
        }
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

    /// <summary>Erlaubt Beta-Treiber für ein Gerät oder nimmt das zurück (F18). Ein schon installierter Beta-Treiber bleibt.</summary>
    public void AllowBeta(string instanceId, bool allowed)
    {
        // Eine noch offene Freigabe verfällt mit dem Abschalten, sonst würde sie beim nächsten Einschalten ohne Klick wirken.
        if (!allowed && _status.Devices.FirstOrDefault(d => Same(d.InstanceId, instanceId)) is { OfferIsBeta: true, OfferKey: { } key })
            _state.Update(s => s with { ApprovedOffers = s.ApprovedOffers.Where(k => !Same(k, key)).ToList() });
        _settings.Update(s =>
        {
            var others = s.Normalized().BetaDevices.Where(i => !Same(i, instanceId));
            return s.Normalized() with { BetaDevices = allowed ? [.. others, instanceId] : [.. others] };
        });
        _status = _status with
        {
            Devices = _status.Devices.Select(d => !Same(d.InstanceId, instanceId) ? d
                : allowed || !d.OfferIsBeta ? d with { BetaAllowed = allowed }
                : d with
                {
                    BetaAllowed = false,
                    State = d.State is DeviceState.Problem or DeviceState.KeinTreiber or DeviceState.Ausgeschlossen ? d.State : DeviceState.Aktuell,
                    OfferKey = null, OfferTitle = null, OfferVersion = null, OfferDate = null, OfferIsBeta = false, OfferProblem = null, Note = null,
                }).ToList(),
        };
    }

    /// <summary>
    /// Speichert die Einstellungen aus dem Einstellungsfenster. Ausschlüsse und Beta-Erlaubnis haben eigene Befehle und können sich
    /// geändert haben, seit das Fenster geladen wurde; dafür gilt immer der Stand des Dienstes.
    /// </summary>
    public void SaveSettingsFromUi(Settings settings) =>
        _settings.Update(s => settings.Normalized() with { Exclusions = s.Normalized().Exclusions, BetaDevices = s.Normalized().BetaDevices });

    /// <summary>Liest die Geräte neu ein, ohne online zu suchen (z. B. beim Start des Dienstes).</summary>
    public async Task RefreshDevicesAsync(CancellationToken ct, bool ownChanges = false)
    {
        var devices = await _inventory.GetDevicesAsync(ct);
        if (_problems is null) await LoadProblemsAsync(ct, online: false);
        var conflicts = DetectExternalChanges(devices, ownChanges);
        var settings = Settings;
        var previous = _status.Devices.ToDictionary(d => d.InstanceId, StringComparer.OrdinalIgnoreCase);
        var dtos = devices.OrderBy(d => d.DeviceClass).ThenBy(d => d.Name).Select(d =>
        {
            var dto = ToDto(d, null, null, settings);
            // Bekannte Angebote behalten, solange der Treiber sich nicht geändert hat.
            if (previous.TryGetValue(d.InstanceId, out var old) && old.OfferKey is not null && old.Version == dto.Version && dto.State == DeviceState.Aktuell)
                dto = dto with { State = old.State, OfferKey = old.OfferKey, OfferTitle = old.OfferTitle, OfferVersion = old.OfferVersion, OfferDate = old.OfferDate, OfferIsBeta = old.OfferIsBeta, OfferProblem = old.OfferProblem, Note = old.Note };
            // Ein Konflikt ist auch ohne neue Suche entscheidbar (z. B. gleich nach dem Neustart).
            else if (dto.State == DeviceState.Aktuell && conflicts.TryGetValue(d.InstanceId, out var c))
                dto = ShowConflict(d, dto, c);
            return dto;
        }).ToList();
        _status = _status with { Devices = dtos };
    }

    /// <summary>Vom Dienst gesetzt: Hat Windows Update seit diesem Zeitpunkt einen Treiber mit dieser Version eingerichtet?</summary>
    public Func<string, DateTime, bool>? InstalledByWindowsUpdate { get; init; }

    /// <summary>
    /// Vergleicht die Treiber mit dem, was der Treiber-Wächter selbst installiert hat, und liefert die offenen Konflikte je Gerät.
    /// Neue Konflikte kommen einmal in den Verlauf (und damit als Benachrichtigung auf den Bildschirm).
    /// </summary>
    private Dictionary<string, InstalledRecord> DetectExternalChanges(IReadOnlyList<DeviceInfo> devices, bool ownChanges = false)
    {
        var result = new Dictionary<string, InstalledRecord>(StringComparer.OrdinalIgnoreCase);
        if (DryRun) return result;
        var state = State;
        var records = new List<InstalledRecord>();
        var known = state.InstalledDrivers.ToDictionary(r => r.InstanceId, StringComparer.OrdinalIgnoreCase);
        var byId = devices.ToDictionary(d => d.InstanceId, StringComparer.OrdinalIgnoreCase);

        // Installationen aus Versionen ohne dieses Gedächtnis: Die Sicherung sagt, wodurch sie ersetzt wurde.
        foreach (var b in state.Backups.OrderBy(b => b.CreatedAt))
            if (!known.ContainsKey(b.InstanceId) && b.ReplacedByOfferKey is { } key && byId.TryGetValue(b.InstanceId, out var d) &&
                d.Driver?.Version is { } v && DriverConflicts.SameVersion(v, b.ReplacedByVersion))
                known[b.InstanceId] = Record(d, key, b.CreatedAt);

        foreach (var record in known.Values)
        {
            // Nicht angeschlossen, oder unsere eigene Installation wartet noch auf den Neustart: später beurteilen.
            if (!byId.TryGetValue(record.InstanceId, out var device) || state.PendingVerifications.Any(p => Same(p.InstanceId, record.InstanceId)))
            {
                records.Add(record);
                continue;
            }
            var current = device.Driver?.Version;
            switch (DriverConflicts.Classify(record, device))
            {
                case ExternalChange.Keiner:
                    records.Add(record with { ReplacedByVersion = null, ConflictNote = null });
                    break;
                case ExternalChange.Abgeloest:
                    // Ein Paket des Treiber-Wächters kann weitere Geräte mit aktualisieren; das ist kein fremder Wechsel.
                    if (ownChanges) records.Add(Record(device, record.OfferKey, _time.GetUtcNow().UtcDateTime));
                    else _log($"{device.Name}: {WhoChanged(record, current!)} Version {current} eingerichtet (vorher {record.Version}).");
                    break;
                case ExternalChange.Konflikt:
                    var open = record;
                    if (!DriverConflicts.SameVersion(record.ReplacedByVersion, current))
                    {
                        open = record with
                        {
                            ReplacedByVersion = current,
                            ConflictNote = $"{WhoChanged(record, current!)} Version {record.Version} durch die ältere Version {current} ersetzt. " +
                                           "Bitte entscheiden: „Jetzt installieren“ holt die neuere zurück, „Installierte Version behalten“ lässt es so.",
                        };
                        if (!Settings.IsDeviceExcluded(device.InstanceId))
                            _history.Add(new HistoryEntry
                            {
                                Time = _time.GetUtcNow().UtcDateTime,
                                Kind = HistoryKind.Hinweis,
                                DeviceName = device.Name,
                                InstanceId = device.InstanceId,
                                OldVersion = record.Version,
                                NewVersion = current,
                                Message = open.ConflictNote,
                            });
                    }
                    records.Add(open);
                    result[device.InstanceId] = open;
                    break;
            }
        }
        if (!records.SequenceEqual(state.InstalledDrivers)) _state.Update(s => s with { InstalledDrivers = records });
        return result;
    }

    private DeviceStatusDto ShowConflict(DeviceInfo device, DeviceStatusDto dto, InstalledRecord c) => dto with
    {
        State = DeviceState.Konflikt, OfferKey = c.OfferKey, OfferTitle = $"Version {c.Version}", OfferVersion = c.Version, OfferDate = c.Date, Note = c.ConflictNote,
        OfferProblem = ProblemOf(device, c.Version),
    };

    private string WhoChanged(InstalledRecord record, string current)
    {
        try
        {
            if (InstalledByWindowsUpdate?.Invoke(current, record.InstalledAt) == true) return "Windows Update hat";
        }
        catch (Exception ex)
        {
            _log($"Updateverlauf von Windows nicht lesbar: {ex.Message}");
        }
        return "Windows oder ein anderes Programm hat";
    }

    private static InstalledRecord Record(DeviceInfo device, string offerKey, DateTime at) => new()
    {
        InstanceId = device.InstanceId,
        OfferKey = offerKey,
        Version = device.Driver!.Version!,
        Date = device.Driver.Date,
        MatchedHardwareId = device.Driver.MatchedHardwareId,
        InstalledAt = at,
    };

    private void RememberInstalled(DeviceInfo device, string offerKey)
    {
        if (device.Driver?.Version is null) return;
        var record = Record(device, offerKey, _time.GetUtcNow().UtcDateTime);
        _state.Update(s => s with { InstalledDrivers = [.. s.InstalledDrivers.Where(r => !Same(r.InstanceId, device.InstanceId)), record] });
    }

    /// <summary>Lässt sich die neuere Version nicht zurückholen, gibt es nichts mehr zu entscheiden.</summary>
    private void CloseConflict(string instanceId)
    {
        if (State.InstalledDrivers.Any(r => Same(r.InstanceId, instanceId) && r.ReplacedByVersion is not null)) ForgetInstalled(instanceId);
    }

    private void ForgetInstalled(string instanceId)
    {
        if (State.InstalledDrivers.Any(r => Same(r.InstanceId, instanceId)))
            _state.Update(s => s with { InstalledDrivers = s.InstalledDrivers.Where(r => !Same(r.InstanceId, instanceId)).ToList() });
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

    private async Task LoadProblemsAsync(CancellationToken ct, bool online = true)
    {
        if (KnownProblems is null) return;
        try
        {
            _problems = await KnownProblems.LoadAsync(online, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Die Warnungen sind eine Zugabe: Ohne sie gelten Wartezeit, Sicherung und Erfolgskontrolle wie bisher.
            _log($"Liste bekannter Probleme: FEHLER, {ex.Message}");
            _history.Add(new HistoryEntry
            {
                Time = _time.GetUtcNow().UtcDateTime,
                Kind = HistoryKind.Hinweis,
                Message = $"Die Liste bekannter Treiberprobleme ist gerade nicht abrufbar, diesmal ohne Warnungen geprüft: {ex.Message}",
            });
        }
    }

    private ProblemNotice? ProblemOf(DeviceInfo device, string? version) =>
        _problems?.FirstOrDefault(p => p.Affects(device, version)) is { } p ? ProblemNotice.From(p) : null;

    /// <summary>Merkt sich eine Meldung und sagt, ob sie neu ist.</summary>
    private bool FirstTime(string key)
    {
        if (State.AnnouncedOffers.Contains(key)) return false;
        _state.Update(s => s with { AnnouncedOffers = [.. s.AnnouncedOffers.TakeLast(499), key] });
        return true;
    }

    private void AnnounceOfferProblem(DeviceInfo device, DriverOffer offer, ProblemNotice problem, UpdateDecision decision)
    {
        if (FirstTime($"{offer.Key}|{problem.Id}"))
            _history.Add(Entry(HistoryKind.Hinweis, device, offer, $"Neuer Treiber mit bekanntem Problem: {problem.Text} {decision.Reason}"));
    }

    private void AnnounceInstalledProblem(DeviceStatusDto device, Settings settings)
    {
        if (device.InstalledProblem is not { } problem || DryRun || settings.IsDeviceExcluded(device.InstanceId)) return;
        // Wer den Treiber trotz Warnung selbst freigegeben hat, weiß es schon.
        if (State.AcknowledgedProblems.Any(k => k.EndsWith("|" + problem.Id, StringComparison.Ordinal))) return;
        if (!FirstTime($"installiert:{device.InstanceId}|{device.Version}|{problem.Id}")) return;
        _history.Add(new HistoryEntry
        {
            Time = _time.GetUtcNow().UtcDateTime,
            Kind = HistoryKind.Hinweis,
            DeviceName = device.Name,
            InstanceId = device.InstanceId,
            NewVersion = device.Version,
            Message = $"Zum installierten Treiber ist ein Problem bekannt: {problem.Text} Läuft alles normal, ist nichts zu tun. " +
                      "Sonst lässt sich unter „Sicherungen“ die vorherige Version zurückholen, falls dort eine liegt.",
        });
    }

    private void ExcludeOffer(DeviceInfo device, string offerKey, string? version, string reason)
    {
        CloseConflict(device.InstanceId);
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
                ? d with { State = DeviceState.Aktuell, OfferKey = null, OfferTitle = null, OfferVersion = null, OfferDate = null, OfferIsBeta = false, OfferProblem = null, Note = $"Version {version} nicht übernommen: {reason}" }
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
        if (GaveUp(state, device, offer)) CloseConflict(device.InstanceId);
        var note = GaveUp(state, device, offer)
            ? GaveUpNote(state, device, offer)
            : $"Letzter Versuch fehlgeschlagen ({state.FailedAttempts[key]} von {MaxAttemptsPerOffer}): {reason.Trim()}";
        _status = _status with
        {
            Devices = _status.Devices.Select(d => Same(d.InstanceId, device.InstanceId)
                ? GaveUp(state, device, offer)
                    ? d with { State = DeviceState.Aktuell, OfferKey = null, OfferTitle = null, OfferVersion = null, OfferDate = null, OfferIsBeta = false, OfferProblem = null, Note = note }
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
    // Je Quelle ein kurzer Satz für den Verlaufseintrag der Prüfung (N12).
    private readonly List<string> _searched = [];

    private string Finish(string result, bool markChecked)
    {
        _state.Update(s => s with
        {
            LastCheckUtc = markChecked ? _time.GetUtcNow().UtcDateTime : s.LastCheckUtc,
            LastCheckResult = result,
        });
        if (markChecked)
            _history.Add(new HistoryEntry
            {
                Time = _time.GetUtcNow().UtcDateTime,
                Kind = HistoryKind.Geprueft,
                Message = $"{result} Gesucht bei: {string.Join("; ", _searched)}.",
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
        HardwareId = d.HardwareIds.FirstOrDefault(),
        IsSigned = d.Driver?.IsSigned,
        InstalledProblem = ProblemOf(d, d.Driver?.Version),
        BetaAllowed = settings.IsBetaAllowed(d.InstanceId),
        OfferIsBeta = decision is { Kind: not DecisionKind.Uebersprungen } && offer?.IsBeta == true,
        State = UpdatePlanner.StateFor(d, decision?.Kind == DecisionKind.Uebersprungen ? null : decision, settings),
        OfferKey = decision?.Kind == DecisionKind.Uebersprungen ? null : offer?.Key,
        OfferTitle = decision?.Kind == DecisionKind.Uebersprungen ? null : offer?.Title,
        OfferVersion = decision?.Kind == DecisionKind.Uebersprungen ? null : offer?.DriverVersion,
        OfferDate = decision?.Kind == DecisionKind.Uebersprungen ? null : offer?.DriverDate,
        Note = decision?.Kind == DecisionKind.Uebersprungen || decision is null ? (d.DisplayOnly ? NetworkPrinters.Note : d.HasProblem ? ProblemCodes.Describe(d.ProblemCode) : null) : decision.Reason,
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

    private bool IsFromPcManufacturer(DriverOffer offer) => _sources.Any(s => s.IsPcManufacturer && s.Id == offer.SourceId);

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
