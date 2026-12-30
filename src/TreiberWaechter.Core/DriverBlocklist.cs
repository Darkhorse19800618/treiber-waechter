using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace TreiberWaechter.Core;

/// <summary>
/// Microsofts Sperrliste für anfällige Treiber (Lastenheft N02, https://aka.ms/VulnerableDriverBlockList).
/// Verglichen werden die Authenticode-Prüfsumme und der ursprüngliche Dateiname mit Versionsbereich.
/// Regeln, die einen Dateinamen nur zusammen mit einem bestimmten Zertifikat sperren, gelten hier vorsichtshalber
/// für jedes Zertifikat. Regeln allein nach Zertifikat werden nicht ausgewertet; sie setzt Windows beim Laden durch.
/// </summary>
public sealed class DriverBlocklist
{
    public const string DownloadUrl = "https://aka.ms/VulnerableDriverBlockList";

    private readonly HashSet<string> _hashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILookup<string, (Version Min, Version? Max)> _names;

    public int HashCount => _hashes.Count;
    public int NameCount => _names.Count;

    private DriverBlocklist(IEnumerable<string> hashes, IEnumerable<(string Name, Version Min, Version? Max)> names)
    {
        _hashes.UnionWith(hashes);
        _names = names.ToLookup(n => n.Name, n => (n.Min, n.Max), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Liest die Richtliniendatei (DriverPolicy_Enforced.xml). Eine leere oder fremde Datei wird abgelehnt.</summary>
    public static DriverBlocklist Parse(string xml)
    {
        var rules = XDocument.Parse(xml).Descendants().Where(e => e.Name.LocalName is "Deny" or "FileAttrib").ToList();
        var hashes = rules.Select(r => (string?)r.Attribute("Hash")).OfType<string>().Where(h => h.Length is 40 or 64 && h.All(Uri.IsHexDigit)).ToList();
        var names = rules.Select(r => (Name: ((string?)r.Attribute("FileName"))?.Trim() ?? "", Min: Ver((string?)r.Attribute("MinimumFileVersion")), Max: Ver((string?)r.Attribute("MaximumFileVersion"))))
            .Where(r => r.Name.Length > 0 && !r.Name.Contains('*'))
            .Select(r => (r.Name, r.Min ?? new Version(0, 0, 0, 0), r.Max)).ToList();
        if (hashes.Count == 0 || names.Count == 0) throw new InvalidDataException("Die Microsoft-Sperrliste ließ sich nicht lesen.");
        return new DriverBlocklist(hashes, names);
    }

    /// <summary>Grund, warum die Datei gesperrt ist, oder null.</summary>
    public string? Check(string fileName, byte[] content, string? originalName, Version? fileVersion)
    {
        foreach (var hash in AuthenticodeHashes(content))
            if (_hashes.Contains(hash)) return $"{fileName} steht auf Microsofts Sperrliste für anfällige Treiber.";
        foreach (var name in new[] { originalName, fileName }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var (min, max) in _names[name.Trim()])
                // Ohne lesbare Version im Zweifel sperren.
                if (fileVersion is null || (fileVersion >= min && (max is null || fileVersion <= max)))
                    return $"{fileName} {fileVersion} steht auf Microsofts Sperrliste für anfällige Treiber.";
        return null;
    }

    /// <summary>Prüft eine Treiberdatei auf der Platte (Versionsangaben gibt es nur unter Windows vollständig).</summary>
    public string? CheckFile(string file)
    {
        var info = FileVersionInfo.GetVersionInfo(file);
        var version = info.FileVersion is null ? null : new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        return Check(Path.GetFileName(file), File.ReadAllBytes(file), info.OriginalFilename, version);
    }

    /// <summary>Lädt die aktuelle Richtliniendatei von Microsoft.</summary>
    public static string Download()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        using var response = http.GetAsync(DownloadUrl).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri is not { Scheme: "https" } final || !final.IdnHost.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Die Adresse der Sperrliste führt nicht zu Microsoft.");
        using var zip = new ZipArchive(response.Content.ReadAsStream());
        var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals("DriverPolicy_Enforced.xml", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Die Sperrliste fehlt im Paket von Microsoft.");
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    /// <summary>SHA-1 und SHA-256 der Programmdatei ohne Prüfsummenfeld und Signatur, wie Windows sie berechnet.</summary>
    public static IEnumerable<string> AuthenticodeHashes(byte[] pe)
    {
        if (SignedParts(pe) is not { } parts) yield break;
        foreach (var algorithm in new[] { HashAlgorithmName.SHA1, HashAlgorithmName.SHA256 })
        {
            using var hash = IncrementalHash.CreateHash(algorithm);
            foreach (var part in parts) hash.AppendData(pe, part.Start, part.End - part.Start);
            yield return Convert.ToHexString(hash.GetHashAndReset());
        }
    }

    private static List<(int Start, int End)>? SignedParts(byte[] pe)
    {
        if (pe.Length < 0x40 || pe[0] != 'M' || pe[1] != 'Z') return null;
        var header = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(0x3C));
        if (header < 0 || header > pe.Length - 24 - 152 || pe[header] != 'P' || pe[header + 1] != 'E') return null;
        var optional = header + 24;
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(optional));
        if (magic is not (0x10B or 0x20B)) return null;
        var checksum = optional + 64;
        var security = optional + (magic == 0x20B ? 112 : 96) + 4 * 8;
        var certificate = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(security));
        var size = BinaryPrimitives.ReadInt32LittleEndian(pe.AsSpan(security + 4));
        var parts = new List<(int, int)> { (0, checksum), (checksum + 4, security) };
        if (certificate > security && size > 0 && certificate <= pe.Length - size)
        {
            parts.Add((security + 8, certificate));
            parts.Add((certificate + size, pe.Length));
        }
        else parts.Add((security + 8, pe.Length));
        return parts;
    }

    private static Version? Ver(string? text) => Version.TryParse(text, out var v) ? v : null;
}
