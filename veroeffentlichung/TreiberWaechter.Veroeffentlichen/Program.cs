using System.Security.Cryptography;
using System.Text.Json;
using TreiberWaechter.Core;

// Signierte Liste bekannter Treiberprobleme (Ablauf „Problemliste“).
// Aufruf: TreiberWaechter.Veroeffentlichen --probleme <pruefdienst/probleme.json> <ausgabe>
if (args is ["--probleme", var input, var target] && Environment.GetEnvironmentVariable("TW_SIGNING_KEY") is { Length: > 0 } problemKey)
{
    using var signer = ECDsa.Create();
    signer.ImportFromPem(problemKey);
    var problems = JsonSerializer.Deserialize<List<KnownProblem>>(File.ReadAllText(input), Json.Options) ?? [];
    // Gesperrte Treiberquellen stehen daneben (Kennungen wie "hp"); ohne Datei ist keine gesperrt.
    var blockedFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(input))!, "gesperrte-quellen.json");
    var blockedSources = File.Exists(blockedFile) ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(blockedFile), Json.Options) ?? [] : [];
    var text = KnownProblemSignature.Sign(new KnownProblemList { CreatedUtc = DateTime.UtcNow, Problems = problems, BlockedSources = blockedSources }, signer);
    // Genau so prüfen, wie es das Programm tut.
    var list = KnownProblemSignature.Verify(text, TrustedKeys.PublicKeyPem);
    File.WriteAllText(target, text);
    Console.WriteLine($"{list.Problems.Count} bekannte Probleme, {list.BlockedSources.Count} gesperrte Quellen, Signatur geprüft.");
    return 0;
}

// Erstellt die signierte Beschreibung einer neuen Programmversion.
// Aufruf: TreiberWaechter.Veroeffentlichen <paket.zip> <version> <ausgabe programm.json>
// Der private Schlüssel kommt aus der Umgebungsvariable TW_SIGNING_KEY.
if (args.Length != 3 || Environment.GetEnvironmentVariable("TW_SIGNING_KEY") is not { Length: > 0 } pem)
{
    Console.Error.WriteLine("Aufruf: <paket.zip> <version> <ausgabe>, dazu TW_SIGNING_KEY.");
    return 2;
}

var bytes = File.ReadAllBytes(args[0]);
using var key = ECDsa.Create();
key.ImportFromPem(pem);
var signed = ProgramReleaseSignature.Sign(new ProgramRelease
{
    Version = args[1],
    Url = $"{ProgramUpdateConfig.DownloadPrefix}v{args[1]}/{Path.GetFileName(args[0])}",
    Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
    Size = bytes.Length,
    PublishedUtc = DateTime.UtcNow,
}, key);

// Genau so prüfen, wie es das Programm tut. Passt der Schlüssel nicht zum eingebauten, bricht der Ablauf hier ab.
var release = ProgramReleaseSignature.Verify(signed, TrustedKeys.PublicKeyPem, ProgramUpdateConfig.DownloadPrefix);
File.WriteAllText(args[2], signed);
Console.WriteLine($"Version {release.Version}: {release.Size} Bytes, SHA-256 {release.Sha256}, Signatur geprüft.");
return 0;
