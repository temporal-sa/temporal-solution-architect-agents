using System.Text.Json;
using SolutionArchitect.Contracts;

namespace SolutionArchitect.DotnetAgents.Mock;

// Typed view of knowledge/mock-azure-knowledge.json (shared with the Python WAF Review agent).

public sealed class KbCondition
{
    public bool Always { get; set; }
    public List<string>? AnyTags { get; set; }
    public List<string>? NotTags { get; set; }
    public List<string>? DesignAny { get; set; }
}

public sealed class KbComponent
{
    public string Key { get; set; } = "";
    public string? Group { get; set; }
    public string Name { get; set; } = "";
    public string Service { get; set; } = "";
    public string Layer { get; set; } = "";
    public string Sku { get; set; } = "";
    public string Purpose { get; set; } = "";
    public List<string> Serves { get; set; } = new();
    public KbCondition? When { get; set; }

    public DesignComponent ToDesignComponent() => new()
    {
        Key = Key,
        Name = Name,
        Service = Service,
        Layer = Layer,
        Sku = Sku,
        Purpose = Purpose,
        Serves = new List<string>(Serves),
    };
}

public sealed class KbSeverityOverride
{
    public List<string> AnyTags { get; set; } = new();
    public string Severity { get; set; } = "medium";
}

public sealed class KbPractice
{
    public string Id { get; set; } = "";
    public string Key { get; set; } = "";
    public string Pillar { get; set; } = "";
    public string Title { get; set; } = "";
    public string Recommendation { get; set; } = "";
    public KbCondition? Applies { get; set; }
    public string Severity { get; set; } = "medium";
    public List<KbSeverityOverride> SeverityOverrides { get; set; } = new();
    public JsonElement Baseline { get; set; }
    public KbComponent? Component { get; set; }
    public string ChangeNote { get; set; } = "";
}

public sealed class KbRoot
{
    public Dictionary<string, int> SeverityWeights { get; set; } = new();
    public List<string> Pillars { get; set; } = new();
    public List<string> FixPriority { get; set; } = new();
    public int MaxMediumFixesPerIteration { get; set; } = 3;
    public List<string> ApprovalSignificantMediumPillars { get; set; } = new();
    public List<string> ApprovalStrictTags { get; set; } = new();
    public List<KbComponent> Components { get; set; } = new();
    public List<KbPractice> Practices { get; set; } = new();
    public Dictionary<string, List<string>> NfrCategoryPractices { get; set; } = new();
}

public sealed class MockKnowledge
{
    private static readonly Lazy<MockKnowledge> Shared = new(Load);

    private MockKnowledge(KbRoot root)
    {
        Root = root;
    }

    public static MockKnowledge Instance => Shared.Value;

    public KbRoot Root { get; }

    public KbPractice? Practice(string key) => Root.Practices.FirstOrDefault(p => p.Key == key);

    /// <summary>Same semantics as sa_agents/knowledge.py::condition_matches.</summary>
    public static bool Matches(KbCondition? cond, ICollection<string> tags, ICollection<string>? designPractices = null)
    {
        if (cond == null)
        {
            return false;
        }

        if (!cond.Always && cond.AnyTags == null && cond.DesignAny == null)
        {
            // Only not_tags (or empty): "everything except".
            return cond.NotTags == null || !cond.NotTags.Any(tags.Contains);
        }

        var result = cond.Always;
        if (!result)
        {
            if (cond.AnyTags != null)
            {
                result = cond.AnyTags.Any(tags.Contains);
            }

            if (cond.DesignAny != null && designPractices != null)
            {
                result = result || cond.DesignAny.Any(designPractices.Contains);
            }
        }

        if (result && cond.NotTags != null && cond.NotTags.Any(tags.Contains))
        {
            return false;
        }

        return result;
    }

    public static string Severity(KbPractice practice, ICollection<string> tags)
    {
        var severity = practice.Severity;
        foreach (var o in practice.SeverityOverrides)
        {
            if (o.AnyTags.Any(tags.Contains))
            {
                severity = o.Severity;
            }
        }

        return severity;
    }

    /// <summary>Is this practice part of the architect's first-draft baseline for these tags?</summary>
    public static bool IsBaseline(KbPractice practice, ICollection<string> tags, ICollection<string> current)
    {
        return practice.Baseline.ValueKind switch
        {
            JsonValueKind.True => Matches(practice.Applies, tags, current),
            JsonValueKind.Object => Matches(practice.Baseline.Deserialize<KbCondition>(TemporalJson.Options), tags),
            _ => false,
        };
    }

    private static MockKnowledge Load()
    {
        var path = DemoPaths.Combine("knowledge", "mock-azure-knowledge.json");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Mock knowledge base not found at {path}. Set DEMO_ROOT to the repository root.");
        }

        var root = JsonSerializer.Deserialize<KbRoot>(File.ReadAllText(path), TemporalJson.Options)
                   ?? throw new InvalidOperationException("Could not parse the mock knowledge base");
        return new MockKnowledge(root);
    }
}
