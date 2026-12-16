using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using TreiberWaechter.Core;

namespace TreiberWaechter.App;

/// <summary>Spricht über die Named Pipe mit dem Hintergrunddienst.</summary>
internal static class ServiceClient
{
    public static async Task<PipeResponse> SendAsync(string command, object? data = null, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
        try
        {
            await using var pipe = new NamedPipeClientStream(".", PipeNames.Service, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(2000, cts.Token);
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            var request = new PipeRequest(command, data is null ? null : JsonSerializer.SerializeToElement(data, Json.Compact));
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, Json.Compact).AsMemory(), cts.Token);
            var line = await reader.ReadLineAsync(cts.Token);
            return line is null
                ? PipeResponse.Failure("Keine Antwort vom Dienst.")
                : JsonSerializer.Deserialize<PipeResponse>(line, Json.Compact) ?? PipeResponse.Failure("Ungültige Antwort.");
        }
        catch (TimeoutException)
        {
            return PipeResponse.Failure("Der Hintergrunddienst läuft nicht. Bitte Treiber-Wächter neu installieren oder den PC neu starten.");
        }
        catch (OperationCanceledException)
        {
            return PipeResponse.Failure("Der Hintergrunddienst antwortet nicht.");
        }
        catch (IOException ex)
        {
            return PipeResponse.Failure($"Verbindung zum Dienst unterbrochen: {ex.Message}");
        }
        catch (UnauthorizedAccessException)
        {
            return PipeResponse.Failure("Kein Zugriff auf den Dienst.");
        }
    }

    public static async Task<T?> GetAsync<T>(string command, object? data = null)
    {
        var response = await SendAsync(command, data);
        return response.Ok && response.Data is { } d ? d.Deserialize<T>(Json.Compact) : default;
    }
}
