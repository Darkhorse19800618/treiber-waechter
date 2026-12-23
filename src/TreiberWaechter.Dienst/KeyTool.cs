using System.Security.Cryptography;

namespace TreiberWaechter.Dienst;

/// <summary>
/// Erzeugt das Schlüsselpaar für die Treiberliste: <c>TreiberWaechter.Dienst.exe --schluessel-erzeugen</c>.
/// Der private Schlüssel kommt als GitHub-Secret TW_SIGNING_KEY in den Prüfdienst und verlässt sonst nie diesen PC.
/// Der öffentliche Schlüssel wird ins Programm eingebaut.
/// </summary>
internal static class KeyTool
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var privatePath = Path.Combine(desktop, "Treiberliste-PRIVATER-Schluessel.txt");
        var publicPath = Path.Combine(desktop, "Treiberliste-oeffentlicher-Schluessel.txt");
        if (File.Exists(privatePath))
        {
            Console.WriteLine($"Es gibt schon einen Schlüssel: {privatePath}");
            Console.WriteLine("Zum Neuerzeugen die Datei vorher löschen.");
        }
        else
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            File.WriteAllText(privatePath, key.ExportPkcs8PrivateKeyPem() + Environment.NewLine);
            File.WriteAllText(publicPath, key.ExportSubjectPublicKeyInfoPem() + Environment.NewLine);
            Console.WriteLine("Schlüsselpaar erzeugt und auf dem Desktop gespeichert:");
            Console.WriteLine($"  PRIVAT (geheim halten, nur ins GitHub-Secret): {privatePath}");
            Console.WriteLine($"  Öffentlich (darf jeder sehen):                {publicPath}");
        }
        Console.WriteLine();
        Console.WriteLine("Zum Schließen Enter drücken.");
        Console.ReadLine();
        return 0;
    }
}
