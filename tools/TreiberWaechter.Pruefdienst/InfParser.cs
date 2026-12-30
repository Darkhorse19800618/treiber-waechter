using System.Globalization;
using System.Text;

namespace TreiberWaechter.Pruefdienst;

/// <summary>Was der Prüfdienst aus einer INF-Datei braucht.</summary>
internal sealed record InfInfo(string? Provider, DateTime? DriverDate, string? DriverVersion, string? CatalogFile, List<string> HardwareIds, string? Class = null);

/// <summary>
/// Liest die für die Treiberliste nötigen Angaben aus einer INF-Datei:
/// Anbieter, DriverVer (Datum und Version), Katalogdatei und die Hardware-IDs für x64.
/// </summary>
internal static class InfParser
{
    public static InfInfo Parse(string text)
    {
        var sections = ReadSections(text);
        var strings = sections.TryGetValue("Strings", out var s) ? ToKeyValues(s) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var version = sections.TryGetValue("Version", out var v) ? ToKeyValues(v) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string? Resolve(string? value)
        {
            if (value is null) return null;
            value = value.Trim().Trim('"');
            if (value.Length > 2 && value[0] == '%' && value[^1] == '%' && strings.TryGetValue(value[1..^1], out var r))
                return r.Trim().Trim('"');
            return value;
        }

        DateTime? date = null;
        string? driverVersion = null;
        if (version.TryGetValue("DriverVer", out var dv))
        {
            var parts = Resolve(dv)!.Split(',', 2, StringSplitOptions.TrimEntries);
            if (DateTime.TryParseExact(parts[0], ["MM/dd/yyyy", "M/d/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                date = d;
            if (parts.Length > 1) driverVersion = parts[1];
        }

        var catalog = version.TryGetValue("CatalogFile.NTamd64", out var c64) ? c64
            : version.TryGetValue("CatalogFile.NT", out var cnt) ? cnt
            : version.GetValueOrDefault("CatalogFile");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (sections.TryGetValue("Manufacturer", out var manufacturers))
        {
            foreach (var line in manufacturers)
            {
                var eq = line.IndexOf('=');
                if (eq < 0) continue;
                var fields = SplitFields(line[(eq + 1)..]);
                if (fields.Count == 0) continue;
                var baseName = fields[0];
                var decorations = fields.Skip(1).ToList();
                var modelSections = new List<string>();
                if (decorations.Count == 0) modelSections.Add(baseName);
                foreach (var deco in decorations)
                {
                    // Nur Abschnitte für 64-Bit-Windows (oder ohne Architekturangabe).
                    if (deco.StartsWith("NTamd64", StringComparison.OrdinalIgnoreCase) ||
                        deco.Equals("NT", StringComparison.OrdinalIgnoreCase) ||
                        deco.StartsWith("NT.", StringComparison.OrdinalIgnoreCase))
                        modelSections.Add($"{baseName}.{deco}");
                }
                foreach (var name in modelSections)
                {
                    if (!sections.TryGetValue(name, out var models)) continue;
                    foreach (var model in models)
                    {
                        var meq = model.IndexOf('=');
                        if (meq < 0) continue;
                        var modelFields = SplitFields(model[(meq + 1)..]);
                        foreach (var id in modelFields.Skip(1))
                            if (id.Length > 0) ids.Add(id);
                    }
                }
            }
        }

        return new InfInfo(Resolve(version.GetValueOrDefault("Provider")), date, driverVersion, Resolve(catalog), ids.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            Resolve(version.GetValueOrDefault("Class")));
    }

    /// <summary>
    /// Kleinste Windows-Build-Nummer laut Herstellerabschnitt, z. B. 22000 bei „NTamd64.10.0.1..22000“; null, wenn die INF
    /// nur für Windows Server gedacht ist (Produkttyp 2 oder 3). Aufbau: NTamd64.Major.Minor.Produkttyp.Suite.Build.
    /// </summary>
    public static int? MinOsBuild(string text)
    {
        if (!ReadSections(text).TryGetValue("Manufacturer", out var lines)) return null;
        int? min = null;
        foreach (var line in lines)
        {
            var fields = SplitFields(line[(line.IndexOf('=') + 1)..]);
            foreach (var deco in fields.Count > 1 ? fields.Skip(1) : [""])
            {
                if (deco.Length > 0 && !deco.StartsWith("NTamd64", StringComparison.OrdinalIgnoreCase) && !deco.Equals("NT", StringComparison.OrdinalIgnoreCase) &&
                    !deco.StartsWith("NT.", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = deco.Split('.');
                if (parts.Length > 3 && parts[3] is ("2" or "3")) continue;
                var build = parts.Length > 5 && int.TryParse(parts[5], out var b) ? b : 0;
                min = Math.Min(min ?? int.MaxValue, build);
            }
        }
        return min is { } m ? Math.Max(m, 19045) : null;
    }

    public static string ReadFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        // INF-Dateien sind oft UTF-16 mit BOM.
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        return Encoding.Latin1.GetString(bytes);
    }

    private static Dictionary<string, List<string>> ReadSections(string text)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        List<string>? current = null;
        var pending = "";
        foreach (var raw in text.Split('\n'))
        {
            var line = StripComment(raw).Trim();
            if (line.EndsWith('\\'))
            {
                pending += line[..^1];
                continue;
            }
            line = (pending + line).Trim();
            pending = "";
            if (line.Length == 0) continue;
            if (line[0] == '[' && line.Contains(']'))
            {
                var name = line[1..line.IndexOf(']')].Trim();
                if (!result.TryGetValue(name, out current)) result[name] = current = [];
                continue;
            }
            current?.Add(line);
        }
        return result;
    }

    private static string StripComment(string line)
    {
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') inQuotes = !inQuotes;
            else if (line[i] == ';' && !inQuotes) return line[..i];
        }
        return line;
    }

    private static Dictionary<string, string> ToKeyValues(List<string> lines)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            var eq = line.IndexOf('=');
            if (eq > 0) d[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return d;
    }

    private static List<string> SplitFields(string value) =>
        value.Split(',').Select(f => f.Trim().Trim('"').Trim()).ToList();
}
