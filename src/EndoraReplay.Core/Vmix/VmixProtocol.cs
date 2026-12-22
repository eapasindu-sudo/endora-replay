using System.Globalization;
using System.Xml.Linq;

namespace EndoraReplay.Core.Vmix;

/// <summary>One vMix input as listed in the vMix XML state.</summary>
public sealed record VmixInput(int Number, string Key, string Title, string ShortTitle, string Type, string State)
{
    public bool IsRunning => string.Equals(State, "Running", StringComparison.OrdinalIgnoreCase);
    public override string ToString() => $"{Number} · {Title}";
}

/// <summary>Point-in-time vMix state, from the XML command.</summary>
public sealed record VmixState(string Version, IReadOnlyList<VmixInput> Inputs, int? Active, int? Preview)
{
    public static readonly VmixState Empty = new("", [], null, null);

    /// <summary>Finds an input by number, key, title or short title (case-insensitive).</summary>
    public VmixInput? Find(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var r = reference.Trim();
        if (int.TryParse(r, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            return Inputs.FirstOrDefault(i => i.Number == n);
        return Inputs.FirstOrDefault(i => string.Equals(i.Key, r, StringComparison.OrdinalIgnoreCase))
            ?? Inputs.FirstOrDefault(i => string.Equals(i.Title, r, StringComparison.OrdinalIgnoreCase))
            ?? Inputs.FirstOrDefault(i => string.Equals(i.ShortTitle, r, StringComparison.OrdinalIgnoreCase));
    }

    public VmixState WithRunning(int number, bool running) => this with
    {
        Inputs = Inputs.Select(i => i.Number == number ? i with { State = running ? "Running" : "Paused" } : i).ToList(),
    };
}

/// <summary>An activator event from <c>SUBSCRIBE ACTS</c>, e.g. <c>ACTS OK InputPlaying 3 1</c>.</summary>
public sealed record VmixActivator(string Name, int? Input, double? Value);

/// <summary>Parsing for the vMix TCP API (port 8099): <c>&lt;command&gt; &lt;status/length&gt; [response]\r\n</c>.</summary>
public static class VmixProtocol
{
    public static VmixState ParseXml(string xml)
    {
        var root = XDocument.Parse(xml).Root ?? throw new FormatException("Empty vMix XML.");
        var inputs = root.Element("inputs")?.Elements("input").Select(e => new VmixInput(
            Int(e.Attribute("number")?.Value) ?? 0,
            e.Attribute("key")?.Value ?? "",
            e.Attribute("title")?.Value ?? "",
            e.Attribute("shortTitle")?.Value ?? "",
            e.Attribute("type")?.Value ?? "",
            e.Attribute("state")?.Value ?? "")).ToList() ?? [];
        return new VmixState(root.Element("version")?.Value ?? "", inputs, Int(root.Element("active")?.Value), Int(root.Element("preview")?.Value));
    }

    /// <summary>Parses an ACTS line. Returns null for anything else (subscribe confirmations, errors).</summary>
    public static VmixActivator? ParseActs(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != "ACTS") return null;
        var i = 1;
        if (parts[i] is "OK") i++;
        else if (parts[i] is "ER") return null;
        if (i >= parts.Length) return null;
        var name = parts[i++];
        int? input = i < parts.Length ? Int(parts[i++]) : null;
        double? value = i < parts.Length && double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        return new VmixActivator(name, input, value);
    }

    /// <summary>Builds a FUNCTION command line. Values are URL-encoded as vMix expects.</summary>
    public static string Function(string function, IReadOnlyDictionary<string, string>? args = null)
    {
        var q = args is null || args.Count == 0 ? "" :
            " " + string.Join("&", args.Select(a => $"{Uri.EscapeDataString(a.Key)}={Uri.EscapeDataString(a.Value)}"));
        return $"FUNCTION {function}{q}\r\n";
    }

    private static int? Int(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
}
