using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace TreiberWaechter.Core;

/// <summary>Ein Paket hat eine Prüfung nicht bestanden und wurde verworfen.</summary>
public sealed class PackageRejectedException(string message) : Exception(message);

/// <summary>Lädt Treiberpakete fortsetzbar und gleicht die Prüfsumme mit der Angabe der Quelle ab (F05).</summary>
public static class PackageDownload
{
    private const int Attempts = 4;
    private static readonly TimeSpan KeepPartial = TimeSpan.FromDays(14);

    /// <summary>Abbruch, wenn so lange gar keine Daten kommen.</summary>
    public static TimeSpan StallTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Pause vor dem nächsten Versuch nach einem Abbruch.</summary>
    public static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <param name="hash">SHA-256, oder MD5, wenn die Quelle nur das angibt (Dell; dort entscheidet danach die Signatur).</param>
    public static async Task<string> FetchAsync(HttpClient http, string url, string target, string hash, CancellationToken ct, long size = 0)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(target))!;
        Directory.CreateDirectory(folder);
        DeleteOldPartials(folder);
        if (!File.Exists(target))
        {
            // Die Prüfsumme im Namen verhindert, dass ein neueres Paket an den Rest eines alten angehängt wird.
            var partial = $"{target}.{hash.ToLowerInvariant()[..Math.Min(8, hash.Length)]}.teil";
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await LoadAsync(http, url, partial, ct);
                    break;
                }
                catch (Exception ex) when (attempt < Attempts && !ct.IsCancellationRequested && IsInterruption(ex))
                {
                    await Task.Delay(RetryDelay, ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new HttpRequestException("Der Download ist stehen geblieben. Er wird beim nächsten Versuch fortgesetzt.");
                }
            }
            File.Move(partial, target, overwrite: true);
        }

        if ((size > 0 && new FileInfo(target).Length != size) || !string.Equals(await HashAsync(target, hash.Length == 32, ct), hash, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(target);
            throw new PackageRejectedException("Die Prüfsumme des Pakets stimmt nicht, es wurde verändert oder beschädigt. Es wurde verworfen.");
        }
        return target;
    }

    private static async Task LoadAsync(HttpClient http, string url, string partial, CancellationToken ct)
    {
        var have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (have > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // Es fehlt nichts mehr, oder der Rest passt nicht: Ist er vollständig, zeigt das die Prüfsumme.
            if (response.Content.Headers.ContentRange?.Length == have) return;
            File.Delete(partial);
            throw new IOException("Der angefangene Download passt nicht mehr und beginnt von vorn.");
        }
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new HttpRequestException("Der Herstellerserver leitet auf eine andere Adresse um; das Paket wird nicht geladen.", null, response.StatusCode);
        response.EnsureSuccessStatusCode();

        // Nur anhängen, wenn der Server wirklich ab der gewünschten Stelle liefert.
        var append = have > 0 && response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From == have;
        if (have > 0 && response.StatusCode == HttpStatusCode.PartialContent && !append)
        {
            File.Delete(partial);
            throw new IOException("Der Server setzt den Download an der falschen Stelle fort.");
        }
        await using var file = new FileStream(partial, append ? FileMode.Append : FileMode.Create, FileAccess.Write);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[81920];
        while (true)
        {
            stall.CancelAfter(StallTimeout);
            var read = await body.ReadAsync(buffer, stall.Token);
            if (read == 0) return;
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    // Abgelehnte Anfragen (404, Umleitung) ändern sich nicht durch Wiederholen; abgerissene Verbindungen schon.
    private static bool IsInterruption(Exception ex) => ex is OperationCanceledException || ex is IOException ||
        ex is HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError };

    private static async Task<string> HashAsync(string file, bool md5, CancellationToken ct)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(md5 ? await MD5.HashDataAsync(stream, ct) : await SHA256.HashDataAsync(stream, ct));
    }

    private static void DeleteOldPartials(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*.teil"))
            try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > KeepPartial) File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
    }
}
