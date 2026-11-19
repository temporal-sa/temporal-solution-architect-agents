using System.Text;
using SolutionArchitect.Contracts;

namespace SolutionArchitect.DotnetAgents.Mock;

/// <summary>
/// Renders an <see cref="ArchitectureDesign"/> as a Mermaid request-path flowchart. Cross-cutting services
/// (identity, secrets, monitoring) are listed in the text instead of drawn, and layers are shown by colour,
/// which keeps Mermaid's automatic layout readable. Mirrors designToMermaid() in the web UI.
/// </summary>
public static class MermaidBuilder
{
    public static readonly HashSet<string> CrossCutting = new() { "entra_id", "key_vault", "monitor" };

    private static readonly (string Layer, string Style)[] LayerStyles =
    {
        ("edge", "fill:#e4ebfb,stroke:#2557d6"),
        ("compute", "fill:#ffffff,stroke:#15233b"),
        ("data", "fill:#e2f2ea,stroke:#1b8a5a"),
        ("integration", "fill:#fbf0d9,stroke:#b87700"),
        ("ai", "fill:#f6e6f0,stroke:#a1307a"),
        ("analytics", "fill:#eef0f3,stroke:#5b6b7f"),
        ("resilience", "fill:#f8e3e1,stroke:#c23b32"),
        ("network", "fill:#f3f6f9,stroke:#5b6b7f"),
        ("security", "fill:#f3f6f9,stroke:#5b6b7f"),
        ("operations", "fill:#f3f6f9,stroke:#5b6b7f"),
    };

    private static readonly Dictionary<string, string> Actors = new()
    {
        ["users"] = "([\"Users\"])",
        ["devices"] = "([\"Devices / sensors\"])",
        ["onprem"] = "[(\"On-premises systems\")]",
    };

    public static string Build(ArchitectureDesign design)
    {
        var byKey = design.Components.GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First());
        var flows = design.DataFlows.Where(f => !CrossCutting.Contains(f.Source) && !CrossCutting.Contains(f.Target)).ToList();
        var used = flows.SelectMany(f => new[] { f.Source, f.Target }).Distinct().ToList();

        var sb = new StringBuilder();
        sb.AppendLine("flowchart LR");
        foreach (var key in used)
        {
            if (Actors.TryGetValue(key, out var shape))
            {
                sb.AppendLine($"  {Id(key)}{shape}");
            }
            else if (byKey.TryGetValue(key, out var component))
            {
                sb.AppendLine($"  {Id(key)}[\"{Escape(component.Name)}\"]");
            }
        }

        foreach (var f in flows)
        {
            var label = string.IsNullOrWhiteSpace(f.Label) ? string.Empty : $"|{Escape(f.Label)}|";
            sb.AppendLine($"  {Id(f.Source)} -->{label} {Id(f.Target)}");
        }

        sb.AppendLine("  classDef actor fill:#15233b,stroke:#15233b,color:#ffffff");
        foreach (var (layer, style) in LayerStyles)
        {
            sb.AppendLine($"  classDef {layer} {style},color:#15233b");
        }

        var actorIds = used.Where(Actors.ContainsKey).Select(Id).ToList();
        if (actorIds.Count > 0)
        {
            sb.AppendLine($"  class {string.Join(",", actorIds)} actor");
        }

        foreach (var (layer, _) in LayerStyles)
        {
            var members = used.Where(k => byKey.TryGetValue(k, out var c) && c.Layer == layer).Select(Id).ToList();
            if (members.Count > 0)
            {
                sb.AppendLine($"  class {string.Join(",", members)} {layer}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>Names of services used by every component (listed under the diagram rather than drawn).</summary>
    public static List<string> CrossCuttingNames(ArchitectureDesign design) =>
        design.Components.Where(c => c.Layer is "security" or "operations" || CrossCutting.Contains(c.Key)).Select(c => c.Name).ToList();

    private static string Id(string key) =>
        "n_" + new string(key.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());

    private static string Escape(string text) =>
        text.Replace("\"", "#quot;", StringComparison.Ordinal).Replace("|", "/", StringComparison.Ordinal);
}
