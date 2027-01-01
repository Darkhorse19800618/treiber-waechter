using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using TreiberWaechter.Core;
using TreiberWaechter.Windows;

namespace TreiberWaechter.Dienst;

/// <summary>
/// Schnittstelle zur Oberfläche. Die Oberfläche läuft ohne Adminrechte (N04) und
/// spricht nur über diese Named Pipe mit dem Dienst. Eine Zeile JSON hin, eine zurück.
/// </summary>
public sealed class PipeServer(
    UpdateEngine engine,
    CheckTrigger trigger,
    SelfUpdater updater,
    WindowsSystemConditions conditions,
    ILogger<PipeServer> logger) : BackgroundService
{
    private const int MaxRequestBytes = 64 * 1024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var pipe = CreatePipe();
            try
            {
                await pipe.WaitForConnectionAsync(stoppingToken);
            }
            catch (IOException ex)
            {
                // Die Oberfläche hat sofort wieder aufgelegt. Das darf den Dienst nicht beenden.
                logger.LogDebug(ex, "Pipe-Verbindung abgebrochen.");
                await pipe.DisposeAsync();
                continue;
            }
            catch
            {
                await pipe.DisposeAsync();
                throw;
            }
            _ = Task.Run(() => HandleAsync(pipe, stoppingToken), stoppingToken);
        }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        // Nur am PC angemeldete Nutzer, keine Netzwerkzugriffe.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));

        return NamedPipeServerStreamAcl.Create(PipeNames.Service, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(timeout.Token);
                if (line is null) return;
                PipeResponse response;
                if (line.Length > MaxRequestBytes)
                {
                    response = PipeResponse.Failure("Anfrage zu groß.");
                }
                else
                {
                    var request = JsonSerializer.Deserialize<PipeRequest>(line, Json.Compact);
                    response = request is null ? PipeResponse.Failure("Leere Anfrage.") : await DispatchAsync(request, ct);
                }
                // Eigene Frist: Ein Zurücksetzen dauert oft länger als die 30 Sekunden zum Lesen der Anfrage.
                using var answer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                answer.CancelAfter(TimeSpan.FromSeconds(30));
                await writer.WriteLineAsync(JsonSerializer.Serialize(response, Json.Compact).AsMemory(), answer.Token);
            }
            catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException)
            {
                logger.LogDebug(ex, "Pipe-Verbindung abgebrochen.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Fehler bei einer Anfrage der Oberfläche.");
            }
        }
        // Die Oberfläche fragt jede Minute nach. Während einer Prüfung nicht dazwischenfunken, danach räumt der Zeitplan auf.
        if (!engine.Status.IsBusy) MemoryRelease.IfDue();
    }

    private async Task<PipeResponse> DispatchAsync(PipeRequest request, CancellationToken ct)
    {
        switch (request.Command)
        {
            case Commands.Status:
                return PipeResponse.Success(engine.Status with { ServiceVersion = typeof(PipeServer).Assembly.GetName().Version?.ToString(3) ?? "", ProgramUpdateMessage = updater.LastMessage });

            case Commands.History:
                var max = request.Data?.ValueKind == JsonValueKind.Number ? request.Data.Value.GetInt32() : 500;
                return PipeResponse.Success(engine.History.ReadLatest(Math.Clamp(max, 1, 5000)));

            case Commands.GetSettings:
                return PipeResponse.Success(engine.Settings);

            case Commands.SaveSettings:
                var settings = Read<Settings>(request);
                if (settings is null) return PipeResponse.Failure("Ungültige Einstellungen.");
                engine.SaveSettingsFromUi(settings);
                return PipeResponse.Success(message: "Einstellungen gespeichert.");

            case Commands.CheckNow:
                trigger.Fire();
                return PipeResponse.Success(message: "Prüfung gestartet.");

            case Commands.UpdateProgram:
                updater.AnnounceSearch();
                trigger.FireProgramUpdate();
                return PipeResponse.Success(message: "Suche nach einer neuen Version gestartet.");

            case Commands.Approve:
                var key = Read<string>(request);
                if (string.IsNullOrWhiteSpace(key)) return PipeResponse.Failure("Kein Update angegeben.");
                engine.Approve(key, despiteProblem: true);
                trigger.Fire();
                return PipeResponse.Success(message: "Freigegeben. Die Installation startet gleich.");

            case Commands.ApproveAll:
                var keys = Read<List<string>>(request)?.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().ToList() ?? [];
                if (keys.Count == 0) return PipeResponse.Failure("Keine Updates angegeben.");
                foreach (var k in keys) engine.Approve(k);
                trigger.Fire();
                return PipeResponse.Success(message: $"{keys.Count} Updates freigegeben. Die Installation startet gleich.");

            case Commands.Backups:
                return PipeResponse.Success(engine.State.Backups.OrderByDescending(b => b.CreatedAt).ToList());

            case Commands.Rollback:
                var backupId = Read<string>(request);
                if (string.IsNullOrWhiteSpace(backupId)) return PipeResponse.Failure("Keine Sicherung angegeben.");
                var (ok, message) = await engine.RollbackAsync(backupId, ct);
                return ok ? PipeResponse.Success(message: message) : PipeResponse.Failure(message);

            case Commands.ExcludeDevice:
            case Commands.ExcludeOffer:
                var ex = Read<ExcludeRequest>(request);
                if (ex is null) return PipeResponse.Failure("Ungültige Anfrage.");
                engine.Exclude(ex.InstanceId, request.Command == Commands.ExcludeOffer ? ex.OfferKey : null);
                return PipeResponse.Success(message: "Ausgeschlossen.");

            case Commands.RemoveExclusion:
                var rm = Read<ExcludeRequest>(request);
                if (rm is null) return PipeResponse.Failure("Ungültige Anfrage.");
                engine.RemoveExclusion(rm.InstanceId, rm.OfferKey);
                return PipeResponse.Success(message: "Ausschluss aufgehoben.");

            case Commands.AllowBeta:
                var beta = Read<BetaRequest>(request);
                if (string.IsNullOrWhiteSpace(beta?.InstanceId)) return PipeResponse.Failure("Ungültige Anfrage.");
                engine.AllowBeta(beta.InstanceId, beta.Allowed);
                if (beta.Allowed) trigger.Fire();
                return PipeResponse.Success(message: beta.Allowed ? "Beta-Treiber erlaubt. Die Suche läuft." : "Beta-Treiber nicht mehr erlaubt.");

            case Commands.UserBusy:
                conditions.ReportUserBusy(request.Data?.ValueKind == JsonValueKind.True);
                return PipeResponse.Success();

            default:
                return PipeResponse.Failure($"Unbekannter Befehl „{request.Command}“.");
        }
    }

    private static T? Read<T>(PipeRequest request) =>
        request.Data is { } data ? data.Deserialize<T>(Json.Compact) : default;
}
