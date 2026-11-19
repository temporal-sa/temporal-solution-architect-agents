using SolutionArchitect.Contracts;

namespace SolutionArchitect.DotnetAgents.Mock;

/// <summary>
/// Deterministic Azure Architect used when LLM_PROVIDER=mock.
///
/// v1 picks services from the knowledge base for the detected requirement tags plus a baseline set of
/// practices. Each refinement applies the practices that close the WAF findings it was given (all high
/// findings plus the top medium findings by pillar priority) - so the Architect ↔ WAF loop genuinely
/// converges over a few iterations, and identical inputs always give identical designs.
/// </summary>
public sealed class MockArchitect
{
    private static readonly Dictionary<string, int> MonthlyCost = new()
    {
        ["front_door"] = 1200, ["app_gateway"] = 900, ["bot_service"] = 150, ["apim"] = 2800, ["aks"] = 9500,
        ["container_apps"] = 4200, ["functions"] = 600, ["temporal"] = 2000, ["cosmos"] = 5200, ["azure_sql"] = 6800,
        ["blob"] = 700, ["service_bus"] = 1400, ["event_hubs"] = 2600, ["iot_hub"] = 2500, ["adx"] = 4800,
        ["azure_openai"] = 6000, ["ai_search"] = 2900, ["azure_ml"] = 3500, ["fabric"] = 8400, ["acs"] = 900,
        ["expressroute"] = 1800, ["entra_id"] = 600, ["key_vault"] = 150, ["secondary_region"] = 0, ["geo_backup"] = 900,
        ["redis"] = 1900, ["private_endpoints"] = 400, ["waf_policy"] = 600, ["defender"] = 1500, ["audit_log"] = 700,
        ["ddos"] = 3000, ["content_safety"] = 500, ["azure_policy"] = 0, ["dps"] = 300, ["cost_mgmt"] = 0,
        ["iac"] = 200, ["monitor"] = 1600, ["chaos_studio"] = 200, ["foundry_eval"] = 300, ["load_testing"] = 250,
        ["store_forward"] = 0, ["managed_identity"] = 0,
    };

    private readonly MockKnowledge kb;

    public MockArchitect(MockKnowledge kb)
    {
        this.kb = kb;
    }

    /// <summary>Phases reported via heartbeats while the agent works.</summary>
    public static readonly string[] Phases =
    {
        "Reviewing requirements and prior feedback",
        "Selecting Azure services",
        "Applying Well-Architected practices",
        "Mapping requirements to components",
        "Recording architecture decisions",
    };

    public ArchitectureDesign Design(ArchitectAgentInput input)
    {
        var req = input.Requirements;
        var tags = new HashSet<string>(req.Tags);
        List<DesignComponent> components;
        List<string> practices;
        var changes = new List<string>();
        var addressed = new List<string>();
        var newPracticeDecisions = new List<(KbPractice Practice, WafFinding Finding)>();

        if (input.PreviousDesign == null)
        {
            (components, practices) = Baseline(tags);
            var workload = string.IsNullOrWhiteSpace(req.WorkloadType) ? "workload" : req.WorkloadType.ToLowerInvariant();
            changes.Add($"Initial design: {components.Count} Azure services selected for a {workload}");
        }
        else
        {
            components = input.PreviousDesign.Components.Select(Clone).ToList();
            practices = new List<string>(input.PreviousDesign.Practices);
            var fixAll = input.ApprovalFeedback.Count > 0;
            foreach (var (practiceKey, finding) in SelectFixes(input.WafFindings, input.RequiredPractices, fixAll))
            {
                if (practices.Contains(practiceKey))
                {
                    continue;
                }

                var practice = kb.Practice(practiceKey);
                if (practice == null)
                {
                    continue;
                }

                practices.Add(practiceKey);
                AddPracticeComponent(components, practice);
                var label = finding != null ? $" ({finding.Id})" : " (approval feedback)";
                changes.Add(practice.ChangeNote + label);
                if (finding != null)
                {
                    addressed.Add(finding.Id);
                    if (finding.Severity == "high")
                    {
                        newPracticeDecisions.Add((practice, finding));
                    }
                }
            }

            foreach (var feedback in input.ApprovalFeedback.Where(f => !f.StartsWith("Resolve WAF-", StringComparison.Ordinal)))
            {
                changes.Add($"Reviewed feedback: {Truncate(feedback, 140)}");
            }

            if (changes.Count == 0)
            {
                changes.Add("No material changes required");
            }
        }

        var multiRegion = practices.Contains("multi_region_dr");
        MapRequirements(req, components, practices);
        var design = new ArchitectureDesign
        {
            RequestId = input.RequestId,
            Version = input.Version,
            Round = input.Round,
            Iteration = input.Iteration,
            Title = req.Title,
            Pattern = Pattern(tags, components, multiRegion),
            PrimaryRegion = "East US 2",
            SecondaryRegion = multiRegion ? "Central US" : string.Empty,
            Components = components,
            DataFlows = DataFlows(components),
            Practices = practices,
            ChangesFromPrevious = changes,
            AddressedFindings = addressed,
            EstMonthlyCostUsd = EstimateCost(components, tags, multiRegion),
        };
        design.Decisions = Decisions(req, tags, design, input.PreviousDesign, newPracticeDecisions);
        design.Summary =
            $"{design.Pattern}. {components.Count} Azure services across {components.Select(c => c.Layer).Distinct().Count()} layers, " +
            $"targeting {req.Availability.TargetSla} availability" +
            (multiRegion ? $" with failover from {design.PrimaryRegion} to {design.SecondaryRegion}" : $" in {design.PrimaryRegion}") +
            $". Estimated run cost ≈ ${design.EstMonthlyCostUsd:N0}/month.";
        return design;
    }

    // ------------------------------------------------------------------------------------ selection
    private (List<DesignComponent>, List<string>) Baseline(ISet<string> tags)
    {
        var components = new List<DesignComponent>();
        var groups = new HashSet<string>();
        foreach (var c in kb.Root.Components)
        {
            if (c.Group != null && groups.Contains(c.Group))
            {
                continue;
            }

            if (MockKnowledge.Matches(c.When, tags))
            {
                components.Add(c.ToDesignComponent());
                if (c.Group != null)
                {
                    groups.Add(c.Group);
                }
            }
        }

        var practices = new List<string>();
        foreach (var p in kb.Root.Practices)
        {
            if (MockKnowledge.IsBaseline(p, tags, practices))
            {
                practices.Add(p.Key);
            }
        }

        foreach (var key in practices)
        {
            var practice = kb.Practice(key);
            if (practice != null)
            {
                AddPracticeComponent(components, practice);
            }
        }

        return (components, practices);
    }

    private IEnumerable<(string PracticeKey, WafFinding? Finding)> SelectFixes(
        List<WafFinding> findings, List<string> requiredPractices, bool fixAll)
    {
        var priority = kb.Root.FixPriority;
        int Rank(WafFinding f) => priority.IndexOf(f.Pillar) is var i and >= 0 ? i : priority.Count;

        var resolvable = findings.Select(f => (Finding: f, Key: string.IsNullOrEmpty(f.Practice) ? GuessPractice(f) : f.Practice))
            .Where(x => !string.IsNullOrEmpty(x.Key))
            .ToList();

        var highs = resolvable.Where(x => x.Finding.Severity == "high");
        var mediums = resolvable.Where(x => x.Finding.Severity == "medium")
            .Select((x, index) => (x, index))
            .OrderBy(t => Rank(t.x.Finding)).ThenBy(t => t.index)
            .Select(t => t.x);
        var lows = resolvable.Where(x => x.Finding.Severity == "low");

        var selected = highs.Concat(fixAll ? mediums : mediums.Take(kb.Root.MaxMediumFixesPerIteration)).ToList();
        if (fixAll)
        {
            selected.AddRange(lows);
        }

        foreach (var x in selected)
        {
            yield return (x.Key!, x.Finding);
        }

        foreach (var key in requiredPractices.Where(k => selected.All(s => s.Key != k)))
        {
            yield return (key, findings.FirstOrDefault(f => f.Practice == key));
        }
    }

    /// <summary>Map an LLM-produced finding (no practice key) to the closest knowledge-base practice.</summary>
    private string? GuessPractice(WafFinding finding)
    {
        var text = $"{finding.Title} {finding.Recommendation}".ToLowerInvariant();
        return kb.Root.Practices
            .Where(p => p.Pillar == finding.Pillar || string.IsNullOrEmpty(finding.Pillar))
            .Select(p => (p.Key, Score: p.Title.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Count(w => w.Length > 4 && text.Contains(w, StringComparison.Ordinal))))
            .Where(x => x.Score >= 2)
            .OrderByDescending(x => x.Score)
            .Select(x => x.Key)
            .FirstOrDefault();
    }

    private static void AddPracticeComponent(List<DesignComponent> components, KbPractice practice)
    {
        if (practice.Component != null && components.All(c => c.Key != practice.Component.Key))
        {
            components.Add(practice.Component.ToDesignComponent());
        }
    }

    // ------------------------------------------------------------------------------------ traceability
    private void MapRequirements(RequirementsDocument req, List<DesignComponent> components, List<string> practices)
    {
        foreach (var c in components)
        {
            c.Addresses.Clear();
        }

        var compute = components.FirstOrDefault(c => c.Key is "aks" or "container_apps") ?? components.First();
        foreach (var r in req.Functional)
        {
            var serving = components.Where(c => c.Serves.Contains(r.Category)).ToList();
            if (serving.Count == 0)
            {
                serving.Add(compute);
            }

            foreach (var c in serving)
            {
                c.Addresses.Add(r.Id);
            }
        }

        foreach (var r in req.NonFunctional)
        {
            var targets = new List<DesignComponent>();
            if (kb.Root.NfrCategoryPractices.TryGetValue(r.Category, out var keys))
            {
                foreach (var key in keys.Where(practices.Contains))
                {
                    var componentKey = kb.Practice(key)?.Component?.Key;
                    var match = componentKey == null ? compute : components.FirstOrDefault(c => c.Key == componentKey) ?? compute;
                    if (!targets.Contains(match))
                    {
                        targets.Add(match);
                    }
                }
            }
            else
            {
                targets.AddRange(components.Where(c => c.Serves.Contains(r.Category)));
                if (targets.Count == 0)
                {
                    targets.Add(compute);
                }
            }

            foreach (var c in targets)
            {
                c.Addresses.Add(r.Id);
            }
        }
    }

    // ------------------------------------------------------------------------------------ narrative
    private static string Pattern(ISet<string> tags, List<DesignComponent> components, bool multiRegion)
    {
        var compute = components.Any(c => c.Key == "aks") ? "microservices on AKS" : "containerized services on Azure Container Apps";
        var prefix = multiRegion
            ? (tags.Contains("mission_critical") ? "Active-active multi-region" : "Multi-region (warm standby)")
            : "Zone-redundant";
        var suffix = new List<string>();
        if (components.Any(c => c.Key == "event_hubs"))
        {
            suffix.Add("event streaming");
        }

        if (components.Any(c => c.Key == "temporal"))
        {
            suffix.Add("durable workflow orchestration");
        }

        if (components.Any(c => c.Key == "azure_openai"))
        {
            suffix.Add("retrieval-augmented generation on Microsoft Foundry");
        }

        return $"{prefix} {compute}" + (suffix.Count > 0 ? $" with {string.Join(" and ", suffix)}" : string.Empty);
    }

    private static List<DataFlow> DataFlows(List<DesignComponent> components)
    {
        var keys = new HashSet<string>(components.Select(c => c.Key));
        var flows = new List<DataFlow>();
        void Add(string from, string to, string label)
        {
            if ((keys.Contains(from) || from is "users" or "devices" or "onprem") && (keys.Contains(to) || to == "onprem"))
            {
                flows.Add(new DataFlow { Source = from, Target = to, Label = label });
            }
        }

        var edge = keys.Contains("front_door") ? "front_door" : "app_gateway";
        var compute = keys.Contains("aks") ? "aks" : "container_apps";
        var data = keys.Contains("cosmos") ? "cosmos" : "azure_sql";

        Add("users", "entra_id", "sign in");
        if (keys.Contains("bot_service"))
        {
            Add("users", "bot_service", "Teams chat");
            Add("bot_service", "apim", "messages");
        }

        Add("users", edge, "HTTPS");
        Add(edge, "apim", "route");
        Add("apim", compute, "API calls");
        Add(compute, data, "read / write");
        Add(compute, "redis", "cache");
        Add(compute, "blob", "documents");
        Add(compute, "temporal", "durable workflows");
        Add(compute, "service_bus", "commands & events");
        Add("service_bus", "functions", "trigger");
        Add("functions", "acs", "SMS / email");
        Add("devices", "dps", "provision");
        Add("devices", "iot_hub", "telemetry");
        Add("iot_hub", "event_hubs", "route");
        Add("event_hubs", "adx", "ingest");
        Add("event_hubs", compute, "stream processing");
        Add("event_hubs", "functions", "alerts");
        Add(compute, "azure_ml", "score");
        Add(compute, "content_safety", "screen prompts");
        Add(compute, "azure_openai", "completions");
        Add(compute, "ai_search", "retrieve");
        Add("ai_search", "blob", "index");
        Add(data, "fabric", "mirror");
        Add("adx", "fabric", "analytics");
        Add(data, "secondary_region", "geo-replication");
        Add(compute, "key_vault", "secrets (managed identity)");
        Add(compute, "monitor", "telemetry");
        if (keys.Contains("expressroute"))
        {
            Add(keys.Contains("service_bus") ? "service_bus" : compute, "expressroute", "integration");
            Add("expressroute", "onprem", "private link");
        }

        return flows;
    }

    private static List<DesignDecision> Decisions(
        RequirementsDocument req,
        ISet<string> tags,
        ArchitectureDesign design,
        ArchitectureDesign? previous,
        List<(KbPractice Practice, WafFinding Finding)> newPracticeDecisions)
    {
        var keys = new HashSet<string>(design.Components.Select(c => c.Key));
        var decisions = new List<DesignDecision>();

        decisions.Add(keys.Contains("aks")
            ? Decision("Compute platform: Azure Kubernetes Service",
                "Run latency-critical services on AKS with dedicated node pools across availability zones.",
                $"{req.Availability.TargetSla} availability and {(req.Scale.LatencyTarget == "" ? "strict latency" : req.Scale.LatencyTarget)} targets need fine-grained control over scheduling, networking and scaling.",
                "Azure Container Apps", "Azure App Service")
            : Decision("Compute platform: Azure Container Apps",
                "Host APIs and background workers on Azure Container Apps with KEDA autoscaling.",
                "Serverless containers minimise platform operations while still supporting event-driven scale-out and Dapr/sidecar patterns.",
                "Azure Kubernetes Service", "Azure App Service"));

        decisions.Add(keys.Contains("cosmos")
            ? Decision("Operational data store: Azure Cosmos DB",
                "Use Cosmos DB for NoSQL with a partition key aligned to the dominant access path.",
                "Horizontal scale, single-digit-millisecond reads and multi-region writes match the throughput and latency requirements.",
                "Azure SQL Database Hyperscale", "Azure Database for PostgreSQL")
            : Decision("System of record: Azure SQL Database",
                "Use Azure SQL Database (Business Critical) for transactional data.",
                "Relational integrity, mature tooling and built-in high availability fit the transactional workload.",
                "Azure Cosmos DB", "Azure Database for PostgreSQL"));

        if (keys.Contains("service_bus") || keys.Contains("event_hubs"))
        {
            decisions.Add(Decision("Integration style: asynchronous messaging",
                keys.Contains("event_hubs")
                    ? "Ingest high-volume events through Event Hubs; use Service Bus or Functions for commands and notifications."
                    : "Decouple services and on-premises systems with Service Bus queues and topics.",
                "Asynchronous messaging absorbs bursts, isolates failures and keeps the core path responsive.",
                "Synchronous REST integration", "Azure Event Grid only"));
        }

        if (keys.Contains("temporal"))
        {
            decisions.Add(Decision("Long-running processes: durable workflow orchestration",
                "Model long-running business processes as durable workflows with automatic retries, timers and human-in-the-loop steps.",
                "Processes span hours or days and integrate unreliable systems; durable execution removes hand-written state machines, retry and compensation code.",
                "Azure Durable Functions", "Azure Logic Apps", "Custom state machine on Service Bus"));
        }

        if (keys.Contains("azure_openai"))
        {
            decisions.Add(Decision("AI platform: Azure OpenAI in Microsoft Foundry with Azure AI Search",
                "Ground model responses with hybrid retrieval from Azure AI Search and enforce document-level security trimming.",
                "Keeps data in the tenant, supports private networking and gives evaluation and tracing through Foundry.",
                "Self-hosted open-weight models", "Third-party SaaS assistant"));
        }

        decisions.Add(design.Practices.Contains("multi_region_dr")
            ? Decision("Regional strategy: multi-region",
                $"Deploy to {design.PrimaryRegion} with {design.SecondaryRegion} as the failover region, geo-replicating data and using health-probe based routing.",
                $"RTO {Minutes(req.Availability.RtoMinutes)} / RPO {Minutes(req.Availability.RpoMinutes)} and regional-loss tolerance cannot be met from a single region.",
                "Single region with zone redundancy", "Backup-and-restore DR")
            : Decision("Regional strategy: single region, zone-redundant",
                $"Deploy to {design.PrimaryRegion} across availability zones; rely on geo-redundant backups for disaster recovery.",
                "Meets the availability target at lower cost and complexity than a multi-region topology.",
                "Active-passive multi-region"));

        decisions.Add(Decision("Identity and secrets",
            "Use Microsoft Entra ID for users, managed identities for service-to-service access and Key Vault for keys and certificates.",
            "Removes credentials from code and configuration and centralises access policy.",
            "Shared access keys", "Self-managed identity provider"));

        // Decisions created by earlier iterations in response to high-severity WAF findings are kept.
        if (previous != null)
        {
            decisions.AddRange(previous.Decisions.Where(d => d.RelatedFindings.Count > 0).Select(d => new DesignDecision
            {
                Title = d.Title,
                Decision = d.Decision,
                Rationale = d.Rationale,
                Alternatives = new List<string>(d.Alternatives),
                RelatedFindings = new List<string>(d.RelatedFindings),
            }));
        }

        foreach (var (practice, finding) in newPracticeDecisions)
        {
            decisions.Add(new DesignDecision
            {
                Title = $"Adopt: {practice.Title}",
                Decision = practice.Recommendation,
                Rationale = $"Raised by the WAF review as {finding.Id} ({finding.Severity}, {finding.Pillar}). {finding.Rationale}",
                Alternatives = new List<string> { "Accept the risk with a documented exception" },
                RelatedFindings = new List<string> { finding.Id },
            });
        }

        for (var i = 0; i < decisions.Count; i++)
        {
            decisions[i].Id = $"ADR-{i + 1:00}";
        }

        return decisions;
    }

    private static DesignDecision Decision(string title, string decision, string rationale, params string[] alternatives) => new()
    {
        Title = title,
        Decision = decision,
        Rationale = rationale,
        Alternatives = alternatives.ToList(),
    };

    private static int EstimateCost(List<DesignComponent> components, ISet<string> tags, bool multiRegion)
    {
        double total = components.Sum(c => MonthlyCost.TryGetValue(c.Key, out var v) ? v : 400);
        if (tags.Contains("burst_scale"))
        {
            total *= 1.25;
        }

        if (tags.Contains("mission_critical"))
        {
            total *= 1.4;
        }

        if (multiRegion)
        {
            total *= 1.65;
        }

        return (int)(Math.Round(total / 100.0) * 100);
    }

    private static DesignComponent Clone(DesignComponent c) => new()
    {
        Key = c.Key,
        Name = c.Name,
        Service = c.Service,
        Layer = c.Layer,
        Sku = c.Sku,
        Purpose = c.Purpose,
        Serves = new List<string>(c.Serves),
        Addresses = new List<string>(c.Addresses),
    };

    private static string Minutes(int minutes) => minutes < 0 ? "n/a" : minutes >= 60 && minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes} min";

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
