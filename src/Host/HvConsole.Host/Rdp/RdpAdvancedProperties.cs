// ============================================================================
// RdpAdvancedProperties.cs - File-driven IMsRdpExtendedSettings properties
// Parses "Name = Value : type" lines from rdp_advanced_properties.txt (next to
// HvConsole.Host.exe, or --rdp-props <path>) so undocumented mstscax.dll
// properties can be injected/tested without rebuilding.
// ============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace HvConsole.Host.Rdp;

public sealed record RdpAdvancedProperty(string Name, object Value, string TypeName, int LineNumber);

public static class RdpAdvancedProperties
{
    public const string DefaultFileName = "rdp_advanced_properties.txt";

    public static readonly string[] SupportedTypes = { "bool", "int", "uint", "float", "double", "string" };

    public static string FilePath { get; set; } = Path.Combine(AppContext.BaseDirectory, DefaultFileName);

    public static string LogFilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VMStream",
        "rdp_advanced_properties.log"
    );

    public static string ReadFileText()
    {
        try
        {
            return File.Exists(FilePath) ? File.ReadAllText(FilePath) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static void WriteFileText(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        File.WriteAllText(FilePath, text, new UTF8Encoding(false));
    }

    public static IReadOnlyList<RdpAdvancedProperty> Load(IReadOnlyDictionary<string, string>? placeholders, List<string> errors)
    {
        if (!File.Exists(FilePath))
        {
            errors.Add($"File not found: {FilePath} (no extended properties applied).");
            return Array.Empty<RdpAdvancedProperty>();
        }

        return Parse(ReadFileText(), placeholders, errors);
    }

    public static IReadOnlyList<RdpAdvancedProperty> Parse(string text, IReadOnlyDictionary<string, string>? placeholders, List<string> errors)
    {
        var result = new List<RdpAdvancedProperty>();
        string[] lines = text.Replace("\r\n", "\n").Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            int lineNumber = i + 1;
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';') || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            int eqIdx = line.IndexOf('=');
            if (eqIdx <= 0)
            {
                errors.Add($"Line {lineNumber}: expected 'Name = Value : type'.");
                continue;
            }

            string name = line[..eqIdx].Trim();
            string rest = line[(eqIdx + 1)..].Trim();
            string? typeName = null;

            int colonIdx = rest.LastIndexOf(':');
            if (colonIdx >= 0)
            {
                string candidate = rest[(colonIdx + 1)..].Trim().ToLowerInvariant();
                if (Array.IndexOf(SupportedTypes, candidate) >= 0)
                {
                    typeName = candidate;
                    rest = rest[..colonIdx].Trim();
                }
            }

            if (rest.Length >= 2 && rest[0] == '"' && rest[^1] == '"')
            {
                rest = rest[1..^1];
            }

            if (placeholders != null)
            {
                foreach (KeyValuePair<string, string> kv in placeholders)
                {
                    rest = rest.Replace("{" + kv.Key + "}", kv.Value, StringComparison.OrdinalIgnoreCase);
                }
            }

            typeName ??= InferType(rest);

            if (!TryConvert(rest, typeName, out object? value))
            {
                errors.Add($"Line {lineNumber}: cannot convert '{rest}' to {typeName} for '{name}'.");
                continue;
            }

            result.Add(new RdpAdvancedProperty(name, value!, typeName, lineNumber));
        }

        return result;
    }

    public static void WriteApplyLog(string header, IEnumerable<string> lines)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogFilePath)!);
            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {header}");
            sb.AppendLine($"Source: {Path.GetFullPath(FilePath)}");
            foreach (string l in lines)
            {
                sb.AppendLine(l);
            }
            File.WriteAllText(LogFilePath, sb.ToString());
        }
        catch
        {
        }
    }

    private static string InferType(string raw)
    {
        if (bool.TryParse(raw, out _)) return "bool";
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return "int";
        return "string";
    }

    private static bool TryConvert(string raw, string typeName, out object? value)
    {
        value = null;
        switch (typeName)
        {
            case "bool":
                if (bool.TryParse(raw, out bool b)) { value = b; return true; }
                if (raw is "1" or "0") { value = raw == "1"; return true; }
                return false;
            case "int":
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)) { value = i; return true; }
                if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out i)) { value = i; return true; }
                return false;
            case "uint":
                if (uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint u)) { value = u; return true; }
                if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                    uint.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out u)) { value = u; return true; }
                return false;
            case "float":
                if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)) { value = f; return true; }
                return false;
            case "double":
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) { value = d; return true; }
                return false;
            case "string":
                value = raw;
                return true;
            default:
                return false;
        }
    }
}
