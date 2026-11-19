using System.Text;
using SolutionArchitect.Contracts;

namespace SolutionArchitect.DotnetAgents.Mock;

/// <summary>Template-based Documentation Agent used when LLM_PROVIDER=mock (one method per section).</summary>
public static class MockDocumentation
{
    public static readonly (string Key, string Title)[] Sections =
    {
        ("overview", "Overview"),
        ("requirements", "Requirements"),
        ("architecture", "Solution architecture"),
        ("components", "Component catalogue"),
        ("cost", "Cost estimate"),
        ("decisions", "Architecture decisions"),
        ("waf", "Well-Architected alignment"),
        ("approval", "Approval & next steps"),
    };

    public static string Header(DocumentationInput input) =>
        $"# {input.Title}\n\n" +
        $"> Solution architecture · design v{input.Design.Version} · WAF score {input.FinalReview.OverallScore}/100 · " +
        $"{(input.Approval.Approved || input.HumanDecision?.Approved == true ? "Approved" : "Not approved")}\n";

    public static string Section(string key, DocumentationInput input) => key switch
    {
        "overview" => Overview(input),
        "requirements" => Requirements(input),
        "architecture" => Architecture(input),
        "components" => Components(input),
        "cost" => Cost(input),
        "decisions" => Decisions(input),
        "waf" => Waf(input),
        "approval" => Approval(input),
        _ => string.Empty,
    };

    private static string Overview(DocumentationInput i)
    {
        var r = i.Requirements;
        var sb = new StringBuilder("## Overview\n\n");
        sb.AppendLine($"{(string.IsNullOrWhiteSpace(r.Summary) ? i.Design.Summary : r.Summary)}\n");
        sb.AppendLine("| | |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| **Workload type** | {Cell(r.WorkloadType)} |");
        sb.AppendLine($"| **Architecture pattern** | {Cell(i.Design.Pattern)} |");
        sb.AppendLine($"| **Availability target** | {Cell(r.Availability.TargetSla)} |");
        sb.AppendLine($"| **RTO / RPO** | {Minutes(r.Availability.RtoMinutes)} / {Minutes(r.Availability.RpoMinutes)} |");
        sb.AppendLine($"| **Regions** | {Cell(i.Design.PrimaryRegion)}{(string.IsNullOrEmpty(i.Design.SecondaryRegion) ? string.Empty : $" → {i.Design.SecondaryRegion} (failover)")} |");
        sb.AppendLine($"| **Compliance** | {Cell(r.Security.Compliance.Count == 0 ? "None stated" : string.Join(", ", r.Security.Compliance))} |");
        sb.AppendLine($"| **Estimated run cost** | ≈ ${i.Design.EstMonthlyCostUsd:N0} / month (indicative) |");
        sb.AppendLine($"| **Design iterations** | {i.Iterations.Count} across {i.Iterations.Select(x => x.Round).Distinct().Count()} round(s) |");
        return sb.ToString();
    }

    private static string Requirements(DocumentationInput i)
    {
        var r = i.Requirements;
        var sb = new StringBuilder("## Requirements\n\n### Functional\n\n| ID | Requirement | Category | Priority |\n|---|---|---|---|\n");
        foreach (var x in r.Functional)
        {
            sb.AppendLine($"| {x.Id} | {Cell(x.Text)} | {x.Category} | {x.Priority} |");
        }

        sb.Append("\n### Non-functional\n\n| ID | Requirement | Category | Priority |\n|---|---|---|---|\n");
        foreach (var x in r.NonFunctional)
        {
            sb.AppendLine($"| {x.Id} | {Cell(x.Text)} | {x.Category} | {x.Priority} |");
        }

        AppendList(sb, "Constraints", r.Constraints);
        AppendList(sb, "Assumptions", r.Assumptions);
        AppendList(sb, "Open questions", r.OpenQuestions);
        return sb.ToString();
    }

    private static string Architecture(DocumentationInput i)
    {
        var d = i.Design;
        var sb = new StringBuilder("## Solution architecture\n\n");
        sb.AppendLine($"{d.Summary}\n");
        sb.AppendLine("```mermaid");
        sb.AppendLine(MermaidBuilder.Build(d));
        sb.AppendLine("```\n");
        var crossCutting = MermaidBuilder.CrossCuttingNames(d);
        if (crossCutting.Count > 0)
        {
            sb.AppendLine($"Cross-cutting services used by every component (not drawn): {string.Join(", ", crossCutting)}.\n");
        }

        sb.AppendLine("**Key flows**\n");
        foreach (var f in d.DataFlows.Take(14))
        {
            sb.AppendLine($"- {Name(d, f.Source)} → {Name(d, f.Target)}: {f.Label}");
        }

        return sb.ToString();
    }

    private static string Components(DocumentationInput i)
    {
        var sb = new StringBuilder("## Component catalogue\n\n| Layer | Service | SKU / tier | Purpose | Addresses |\n|---|---|---|---|---|\n");
        foreach (var c in i.Design.Components.OrderBy(c => c.Layer, StringComparer.Ordinal).ThenBy(c => c.Name, StringComparer.Ordinal))
        {
            sb.AppendLine($"| {c.Layer} | {Cell(c.Name)} | {Cell(c.Sku)} | {Cell(c.Purpose)} | {string.Join(", ", c.Addresses)} |");
        }

        return sb.ToString();
    }

    private static string Cost(DocumentationInput i)
    {
        var estimate = i.Grounding?.CostEstimate;
        var sb = new StringBuilder("## Cost estimate\n\n");
        if (estimate == null)
        {
            sb.AppendLine($"No Azure pricing data was available; the architect's estimate is ≈ ${i.Design.EstMonthlyCostUsd:N0} / month.");
            return sb.ToString();
        }

        sb.AppendLine($"Estimated run cost: **${estimate.MonthlyTotalUsd:N0} / month** ({estimate.Source}).\n");
        sb.AppendLine("| Service | SKU / tier | Region | Monthly (USD) |\n|---|---|---|---|");
        foreach (var item in estimate.LineItems.OrderByDescending(x => x.MonthlyUsd))
        {
            sb.AppendLine($"| {Cell(item.Service)} | {Cell(item.Sku)} | {Cell(item.Region)} | {item.MonthlyUsd:N0} |");
        }

        AppendList(sb, "Assumptions", estimate.Assumptions);
        return sb.ToString();
    }

    private static string Decisions(DocumentationInput i)
    {
        var sb = new StringBuilder("## Architecture decisions\n\n");
        foreach (var d in i.Design.Decisions)
        {
            sb.AppendLine($"### {d.Id} - {d.Title}\n");
            sb.AppendLine($"- **Decision:** {d.Decision}");
            sb.AppendLine($"- **Rationale:** {d.Rationale}");
            if (d.Alternatives.Count > 0)
            {
                sb.AppendLine($"- **Alternatives considered:** {string.Join("; ", d.Alternatives)}");
            }

            if (d.RelatedFindings.Count > 0)
            {
                sb.AppendLine($"- **Related WAF findings:** {string.Join(", ", d.RelatedFindings)}");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string Waf(DocumentationInput i)
    {
        var review = i.FinalReview;
        var sb = new StringBuilder("## Well-Architected alignment\n\n");
        sb.AppendLine($"{review.Summary}\n");
        sb.AppendLine("| Pillar | Score | Summary |\n|---|---|---|");
        foreach (var p in review.PillarScores)
        {
            sb.AppendLine($"| {p.Pillar} | {p.Score} | {Cell(p.Summary)} |");
        }

        sb.AppendLine("\n### Refinement history\n");
        sb.AppendLine("| Round | Version | WAF score | High | Medium | Low | Findings addressed |\n|---|---|---|---|---|---|---|");
        foreach (var it in i.Iterations)
        {
            sb.AppendLine($"| {it.Round} | v{it.Version} | {it.Score} | {it.HighFindings} | {it.MediumFindings} | {it.LowFindings} | {(it.AddressedFindings.Count == 0 ? "-" : string.Join(", ", it.AddressedFindings))} |");
        }

        if (i.PolicyCheck != null)
        {
            var deny = i.PolicyCheck.Violations.Count(v => v.Effect == "deny");
            var audit = i.PolicyCheck.Violations.Count(v => v.Effect == "audit");
            sb.AppendLine($"\n### Azure Policy\n\n{i.PolicyCheck.Initiative}: {(i.PolicyCheck.Compliant ? "compliant" : "non-compliant")} " +
                          $"({deny} deny, {audit} audit result(s), {i.PolicyCheck.Source}).\n");
            foreach (var v in i.PolicyCheck.Violations)
            {
                sb.AppendLine($"- **{v.Effect}** {v.PolicyName}: {v.Message}");
            }
        }

        if (review.Findings.Count > 0)
        {
            sb.AppendLine("\n### Remaining recommendations\n");
            foreach (var f in review.Findings)
            {
                sb.AppendLine($"- **{f.Id}** ({f.Severity}, {f.Pillar}) - {f.Title}: {f.Recommendation}");
            }
        }

        return sb.ToString();
    }

    private static string Approval(DocumentationInput i)
    {
        var a = i.Approval;
        var sb = new StringBuilder("## Approval & next steps\n\n");
        sb.AppendLine($"**Approval Agent:** {(a.Approved ? "approved" : "not approved")} - {a.Rationale}\n");
        if (i.HumanDecision != null)
        {
            sb.AppendLine($"**Human sign-off:** {(i.HumanDecision.Approved ? "approved" : "changes requested")} by {i.HumanDecision.Reviewer}" +
                          (string.IsNullOrWhiteSpace(i.HumanDecision.Comments) ? string.Empty : $" - \"{i.HumanDecision.Comments}\"") + "\n");
        }

        var satisfied = a.Traceability.Count(t => t.Satisfied);
        sb.AppendLine($"**Traceability:** {satisfied}/{a.Traceability.Count} requirements satisfied.\n");
        sb.AppendLine("| Requirement | Satisfied | Addressed by |\n|---|---|---|");
        foreach (var t in a.Traceability)
        {
            sb.AppendLine($"| {t.RequirementId} | {(t.Satisfied ? "✅" : "❌")} | {Cell(t.Components.Count > 0 ? string.Join(", ", t.Components) : t.Note)} |");
        }

        AppendList(sb, "Conditions / follow-ups", a.Conditions);
        sb.AppendLine("\n### Next steps\n");
        sb.AppendLine("1. Review this document with security, operations and the workload owner.");
        sb.AppendLine("2. Convert the component catalogue into Bicep/Terraform modules and a landing-zone deployment.");
        sb.AppendLine("3. Schedule the load test and DR drill called out in the WAF alignment section.");
        return sb.ToString();
    }

    private static void AppendList(StringBuilder sb, string title, List<string> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        sb.AppendLine($"\n### {title}\n");
        foreach (var item in items)
        {
            sb.AppendLine($"- {item}");
        }
    }

    private static string Name(ArchitectureDesign d, string key) => key switch
    {
        "users" => "Users",
        "devices" => "Devices",
        "onprem" => "On-premises systems",
        _ => d.Components.FirstOrDefault(c => c.Key == key)?.Name ?? key,
    };

    private static string Cell(string text) => (text ?? string.Empty).Replace("|", "/", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static string Minutes(int minutes) => minutes < 0 ? "not specified" : minutes >= 60 && minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes} min";
}
