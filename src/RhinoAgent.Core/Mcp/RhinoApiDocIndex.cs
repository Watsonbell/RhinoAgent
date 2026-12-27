using System.Collections.Concurrent;
using System.Text.Json;
using System.Xml.Linq;

namespace RhinoAgent.Core.Mcp;

/// <summary>
/// Offline index over the local RhinoCommon.xml API documentation shipped with Rhino 8.
/// Lets the agent verify real RhinoCommon class/method signatures before writing Python/C# scripts,
/// reducing hallucinated API names without any network access.
/// </summary>
public sealed class RhinoApiDocIndex
{
    private sealed record ApiEntry(string Name, string Kind, string Summary);

    private const string EnvDir = "RHINOAGENT_RHINO_SYSTEM_DIR";
    private static readonly Lazy<RhinoApiDocIndex> Shared = new(() => new RhinoApiDocIndex());
    public static RhinoApiDocIndex Instance => Shared.Value;

    private readonly object _gate = new();
    private List<ApiEntry>? _entries;
    private string _sourcePath = string.Empty;

    public string SourcePath => _sourcePath;
    public int EntryCount => EnsureLoaded().Count;

    public void UsePath(string? xmlPath)
    {
        if (string.IsNullOrWhiteSpace(xmlPath) || !File.Exists(xmlPath)) return;
        lock (_gate)
        {
            if (string.Equals(_sourcePath, xmlPath, StringComparison.OrdinalIgnoreCase)) return;
            _sourcePath = xmlPath;
            _entries = null;
        }
    }

    public string Search(string query, int limit = 8)
    {
        var entries = EnsureLoaded();
        var q = (query ?? string.Empty).Trim().ToLowerInvariant();
        if (q.Length == 0 || entries.Count == 0)
        {
            return JsonSerializer.Serialize(new
            {
                success = entries.Count > 0,
                source = SourcePath,
                indexSize = entries.Count,
                note = entries.Count > 0 ? "Provide a type or method keyword, e.g. 'Brep.Fillet', 'CreateLoft', 'NurbsCurve'." :
                    "RhinoCommon.xml not found. Set RHINOAGENT_RHINO_SYSTEM_DIR to Rhino's System folder.",
                matches = Array.Empty<object>()
            });
        }

        var terms = q.Split([' ', ',', '.', ':'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2).Distinct().ToArray();
        var scored = new List<(double Score, ApiEntry Entry)>();
        foreach (var e in entries)
        {
            var lower = e.Name.ToLowerInvariant();
            double score = 0;
            if (lower.Contains(q)) score += 100;
            foreach (var term in terms)
            {
                if (lower.EndsWith("." + term, StringComparison.Ordinal)) score += 40;
                else if (lower.Contains(term, StringComparison.Ordinal)) score += 18;
                if (e.Summary.ToLowerInvariant().Contains(term, StringComparison.Ordinal)) score += 4;
            }
            if (score > 0) scored.Add((score, e));
        }

        var top = scored.OrderByDescending(x => x.Score)
            .ThenBy(x => x.Entry.Name.Length)
            .Take(Math.Clamp(limit, 1, 20))
            .Select(x => new
            {
                name = x.Entry.Name,
                kind = x.Entry.Kind,
                summary = x.Entry.Summary.Length > 260 ? x.Entry.Summary[..260] + "…" : x.Entry.Summary
            })
            .ToList();

        return JsonSerializer.Serialize(new
        {
            success = true,
            source = SourcePath,
            indexSize = entries.Count,
            matches = top
        });
    }

    private List<ApiEntry> EnsureLoaded()
    {
        if (_entries != null) return _entries;
        lock (_gate)
        {
            if (_entries != null) return _entries;
            var path = ResolveXmlPath();
            var list = new List<ApiEntry>();
            if (path.Length > 0 && File.Exists(path))
            {
                try
                {
                    var doc = XDocument.Load(path);
                    foreach (var member in doc.Descendants("member"))
                    {
                        var name = member.Attribute("name")?.Value ?? string.Empty;
                        if (name.Length < 4) continue;
                        var kind = name[0].ToString();
                        var summaryNode = member.Element("summary");
                        var summary = summaryNode == null ? string.Empty : summaryNode.Value.Trim();
                        list.Add(new ApiEntry(name[2..], kind, summary));
                    }
                    _sourcePath = path;
                }
                catch
                {
                    list.Clear();
                }
            }
            _entries = list;
            return list;
        }
    }

    private static string ResolveXmlPath()
    {
        var envDir = Environment.GetEnvironmentVariable(EnvDir);
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            var candidate = Path.Combine(envDir.Trim(), "RhinoCommon.xml");
            if (File.Exists(candidate)) return candidate;
        }

        var envFull = Environment.GetEnvironmentVariable("RHINOAGENT_RHINOCOMMON_XML");
        if (!string.IsNullOrWhiteSpace(envFull) && File.Exists(envFull)) return envFull;

        string[] candidates =
        [
            @"D:\Programs\Rhino 8\System\RhinoCommon.xml",
            @"C:\Program Files\Rhino 8\System\RhinoCommon.xml",
            @"C:\Program Files\McNeel\Rhinoceros 8.0\System\RhinoCommon.xml"
        ];
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        return string.Empty;
    }
}
