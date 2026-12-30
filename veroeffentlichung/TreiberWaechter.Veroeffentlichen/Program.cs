using System.Security.Cryptography;
using TreiberWaechter.Core;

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
