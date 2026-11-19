using SolutionArchitect.Contracts;

namespace SolutionArchitect.DotnetAgents.Mock;

/// <summary>
/// Deterministic Approval Agent used when LLM_PROVIDER=mock. Approves only when
/// (1) every requirement traces to the design, (2) no significant WAF finding remains open and
/// (3) Azure Policy reports no deny violation.
/// "Significant" = any high finding, plus medium Reliability/Security findings for strictly regulated
/// workloads (HIPAA in the knowledge base) - which is why the pharmacy sample goes through a second round.
/// </summary>
public sealed class MockApproval
{
    private readonly MockKnowledge kb;

    public MockApproval(MockKnowledge kb)
    {
        this.kb = kb;
    }

    public static readonly string[] Phases =
    {
        "Tracing functional requirements to components",
        "Tracing non-functional requirements to practices",
        "Checking open WAF findings and Azure Policy results",
        "Recording decision",
    };

    public ApprovalDecision Decide(ApprovalInput input)
    {
        var req = input.Requirements;
        var design = input.Design;
        var tags = new HashSet<string>(req.Tags);
        var strict = kb.Root.ApprovalStrictTags.Where(tags.Contains).ToList();

        var significant = input.FinalReview.Findings.Where(f =>
            f.Severity == "high" ||
            (f.Severity == "medium" && strict.Count > 0 && kb.Root.ApprovalSignificantMediumPillars.Contains(f.Pillar))).ToList();

        var trace = new List<TraceItem>();
        var unsatisfied = new List<Requirement>();
        var requiredPractices = new List<string>();
        foreach (var r in req.All())
        {
            var componentKeys = design.Components.Where(c => c.Addresses.Contains(r.Id)).Select(c => c.Key).ToList();
            bool satisfied;
            string note;
            if (r.Kind == "non_functional" && kb.Root.NfrCategoryPractices.TryGetValue(r.Category, out var practiceKeys))
            {
                var applied = practiceKeys.Where(design.Practices.Contains).ToList();
                satisfied = applied.Count > 0;
                note = satisfied
                    ? $"Supported by practice(s): {string.Join(", ", applied)}"
                    : $"No {r.Category} practice in the design (expected one of: {string.Join(", ", practiceKeys)})";
                if (!satisfied)
                {
                    var suggestion = practiceKeys
                        .Select(k => kb.Practice(k))
                        .FirstOrDefault(p => p != null && MockKnowledge.Matches(p.Applies, tags, design.Practices))?.Key
                        ?? practiceKeys[0];
                    requiredPractices.Add(suggestion);
                }
            }
            else
            {
                satisfied = componentKeys.Count > 0 || r.Category == "general";
                note = satisfied ? $"Addressed by {string.Join(", ", componentKeys.DefaultIfEmpty("platform defaults"))}" : "No component addresses this requirement";
            }

            if (!satisfied)
            {
                unsatisfied.Add(r);
            }

            trace.Add(new TraceItem { RequirementId = r.Id, Satisfied = satisfied, Components = componentKeys, Note = note });
        }

        foreach (var f in significant.Where(f => !string.IsNullOrEmpty(f.Practice) && !requiredPractices.Contains(f.Practice)))
        {
            requiredPractices.Add(f.Practice);
        }

        var policyViolations = input.PolicyCheck?.Violations ?? new List<PolicyViolation>();
        var denies = policyViolations.Where(v => v.Effect == "deny").ToList();
        foreach (var v in denies.Where(v => !string.IsNullOrEmpty(v.Practice) && !requiredPractices.Contains(v.Practice)))
        {
            requiredPractices.Add(v.Practice);
        }

        var approved = significant.Count == 0 && unsatisfied.Count == 0 && denies.Count == 0;
        var feedback = new List<string>();
        feedback.AddRange(significant.Select(f =>
            $"Resolve {f.Id} ({f.Severity}, {f.Pillar}): {f.Title} - {f.Recommendation}" +
            (f.Severity == "medium" ? $" [blocking because the workload is {string.Join("/", strict).ToUpperInvariant()}]" : string.Empty)));
        feedback.AddRange(unsatisfied.Select(r => $"{r.Id} ({r.Category}) is not supported by the design: {r.Text}"));
        feedback.AddRange(denies.Select(v => $"Azure Policy deny - {v.PolicyName}: {v.Message} Remediation: {v.Remediation}"));

        var conditions = input.FinalReview.Findings.Where(f => !significant.Contains(f))
            .Select(f => $"Track {f.Id} ({f.Severity}): {f.Title}")
            .ToList();
        conditions.AddRange(policyViolations.Where(v => v.Effect != "deny")
            .Select(v => $"Azure Policy audit - {v.PolicyName}: {v.Remediation}"));

        var satisfiedCount = trace.Count(t => t.Satisfied);
        var rationale = approved
            ? $"Design v{design.Version} satisfies {satisfiedCount}/{trace.Count} requirements and has no blocking WAF findings " +
              $"(score {input.FinalReview.OverallScore}/100). {conditions.Count} non-blocking recommendation(s) are tracked as conditions."
            : $"Design v{design.Version} is not approved: {significant.Count} blocking WAF finding(s), {unsatisfied.Count} unmet requirement(s)" +
              $" and {denies.Count} Azure Policy deny violation(s)." +
              (strict.Count > 0 && significant.Any(f => f.Severity == "medium")
                  ? $" {string.Join("/", strict).ToUpperInvariant()} workloads require every Reliability and Security finding to be closed before approval."
                  : string.Empty);

        return new ApprovalDecision
        {
            Round = input.Round,
            DesignVersion = design.Version,
            Approved = approved,
            Rationale = rationale,
            Traceability = trace,
            UnresolvedFindings = significant.Select(f => f.Id).ToList(),
            Feedback = feedback,
            Conditions = conditions,
            RequiredPractices = requiredPractices,
        };
    }
}
