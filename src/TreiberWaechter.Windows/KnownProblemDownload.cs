using TreiberWaechter.Core;

namespace TreiberWaechter.Windows;

/// <summary>Liste bekannter Treiberprobleme (F19) aus dem Zweig "probleme", mit derselben Signaturprüfung wie die Treiberliste.</summary>
public static class KnownProblemDownload
{
    public static IKnownProblemSource Create(string folder, Action<string>? log) =>
        new KnownProblemStore(Path.Combine(folder, "bekannte-probleme.json"), Environment.OSVersion.Version.Build, DownloadAsync, TrustedKeys.PublicKeyPem, log);

    private static async Task<string> DownloadAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(1), MaxResponseContentBufferSize = 5_000_000 };
        return await http.GetStringAsync(KnownProblemConfig.Url, ct);
    }
}
