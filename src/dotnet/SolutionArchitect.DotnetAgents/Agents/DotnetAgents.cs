using System.Text.Json;
using System.Text.RegularExpressions;
using SolutionArchitect.Contracts;
using SolutionArchitect.DotnetAgents.Llm;
using SolutionArchitect.DotnetAgents.Mock;
using Temporalio.Activities;
using Temporalio.Exceptions;

namespace SolutionArchitect.DotnetAgents.Agents;

// ---------------------------------------------------------------------------------------------
// The three .NET agents. Each is a plain Temporal Activity: the workflow decides *when* it runs, Temporal
// decides *where* (any worker polling sa-dotnet-agents) and retries it on failure. The agent body is just
// "call the model (or the deterministic mock) and return a typed result".
// ---------------------------------------------------------------------------------------------

/// <summary>Azure Architect Agent: creates and refines the Azure solution architecture.</summary>
public sealed class ArchitectAgent
{
    private readonly LlmSettings llm;
    private readonly string identity;
    private readonly ChatCompletionClient chat;

    public ArchitectAgent(LlmSettings llm, string identity)
    {
        this.llm = llm;
        this.identity = identity;
        chat = new ChatCompletionClient(llm);
    }

    [Activity(ActivityNames.ArchitectAgent)]
    public async Task<ArchitectureDesign> DesignAsync(ArchitectAgentInput input)
    {
        var run = new AgentRun("architect", "Azure Architect Agent", input.AgentSettings, llm, identity);
        ConsoleLog.Info($"▶ Azure Architect Agent · design v{input.Version} (round {input.Round}, iteration {input.Iteration}) · attempt {run.Attempt} · {llm.Label}");
        await run.ChaosBeforeWorkAsync();

        var prompt = PromptLibrary.Load("architect_agent");
        ArchitectureDesign design;
        if (llm.IsMock)
        {
            var phases = MockArchitect.Phases;
            for (var i = 0; i < phases.Length; i++)
            {
                await run.ThinkAsync(phases[i], i + 1, phases.Length, 1.1);
            }

            design = new MockArchitect(MockKnowledge.Instance).Design(input);
            run.AddEstimatedUsage(prompt.Length + Serialize(input).Length, Serialize(design).Length);
        }
        else
        {
            run.Heartbeat("Calling model", 1, 2);
            var user = JsonSerializer.Serialize(
                new
                {
                    requirements = input.Requirements,
                    iteration = input.Iteration,
                    version = input.Version,
                    previous_design = input.PreviousDesign,
                    waf_findings = input.WafFindings,
                    azure_feedback = input.PreviousGrounding,
                    approval_feedback = input.ApprovalFeedback,
                },
                TemporalJson.Options);
            var result = await chat.CompleteJsonAsync(
                prompt, user, "architecture_design", () => run.Heartbeat($"Designing with {llm.Model}", 1, 2), run.CancellationToken,
                maxTokens: Math.Max(llm.MaxTokens, 24000));
            run.AddUsage(result.InputTokens, result.OutputTokens);
            run.Heartbeat("Validating design", 2, 2);
            design = LlmJson.Deserialize<ArchitectureDesign>(result.Json);
            if (design.Components.Count == 0)
            {
                throw new ApplicationFailureException("Model returned a design with no components", errorType: "InvalidModelOutputError");
            }

            design.RequestId = input.RequestId;
            design.Version = input.Version;
            design.Round = input.Round;
            design.Iteration = input.Iteration;
            design.Title = string.IsNullOrWhiteSpace(design.Title) ? input.Requirements.Title : design.Title;
        }

        run.ChaosAfterWork();
        design.AgentMeta = run.Meta();
        ConsoleLog.Ok($"✔ Azure Architect Agent · design v{design.Version}: {design.Components.Count} components" +
                      (design.AddressedFindings.Count > 0 ? $", addressed {string.Join(", ", design.AddressedFindings)}" : string.Empty));
        return design;
    }

    private static string Serialize(object value) => JsonSerializer.Serialize(value, TemporalJson.Options);
}

/// <summary>Approval Agent: verifies requirements are satisfied and significant WAF findings are addressed.</summary>
public sealed class ApprovalAgent
{
    private readonly LlmSettings llm;
    private readonly string identity;
    private readonly ChatCompletionClient chat;

    public ApprovalAgent(LlmSettings llm, string identity)
    {
        this.llm = llm;
        this.identity = identity;
        chat = new ChatCompletionClient(llm);
    }

    [Activity(ActivityNames.ApprovalAgent)]
    public async Task<ApprovalDecision> ApproveAsync(ApprovalInput input)
    {
        var run = new AgentRun("approval", "Approval Agent", input.AgentSettings, llm, identity);
        ConsoleLog.Info($"▶ Approval Agent · design v{input.Design.Version} (round {input.Round}) · attempt {run.Attempt} · {llm.Label}");
        await run.ChaosBeforeWorkAsync();

        var prompt = PromptLibrary.Load("approval_agent");
        ApprovalDecision decision;
        if (llm.IsMock)
        {
            var phases = MockApproval.Phases;
            for (var i = 0; i < phases.Length; i++)
            {
                await run.ThinkAsync(phases[i], i + 1, phases.Length, 1.0);
            }

            decision = new MockApproval(MockKnowledge.Instance).Decide(input);
            run.AddEstimatedUsage(prompt.Length + JsonSerializer.Serialize(input, TemporalJson.Options).Length, JsonSerializer.Serialize(decision, TemporalJson.Options).Length);
        }
        else
        {
            run.Heartbeat("Calling model", 1, 2);
            var user = JsonSerializer.Serialize(
                new
                {
                    requirements = input.Requirements,
                    design = input.Design,
                    final_review = input.FinalReview,
                    policy_check = input.PolicyCheck,
                    azure_checks = input.Grounding,
                },
                TemporalJson.Options);
            var result = await chat.CompleteJsonAsync(
                prompt, user, "approval", () => run.Heartbeat($"Reviewing with {llm.Model}", 1, 2), run.CancellationToken);
            run.AddUsage(result.InputTokens, result.OutputTokens);
            decision = LlmJson.Deserialize<ApprovalDecision>(result.Json);
            decision.Round = input.Round;
            decision.DesignVersion = input.Design.Version;
        }

        run.ChaosAfterWork();
        decision.AgentMeta = run.Meta();
        if (decision.Approved)
        {
            ConsoleLog.Ok($"✔ Approval Agent · design v{input.Design.Version} APPROVED");
        }
        else
        {
            ConsoleLog.Warn($"✔ Approval Agent · design v{input.Design.Version} sent back: {string.Join(", ", decision.UnresolvedFindings.DefaultIfEmpty("traceability gaps"))}");
        }

        return decision;
    }
}

/// <summary>
/// Documentation Agent: writes the final architecture document section by section, checkpointing each
/// finished section in its heartbeat so a crashed attempt resumes instead of rewriting everything.
/// </summary>
public sealed class DocumentationAgent
{
    private readonly LlmSettings llm;
    private readonly string identity;
    private readonly ChatCompletionClient chat;

    public DocumentationAgent(LlmSettings llm, string identity)
    {
        this.llm = llm;
        this.identity = identity;
        chat = new ChatCompletionClient(llm);
    }

    [Activity(ActivityNames.DocumentationAgent)]
    public async Task<ArchitectureDocument> WriteAsync(DocumentationInput input)
    {
        var run = new AgentRun("documentation", "Documentation Agent", input.AgentSettings, llm, identity);
        var sections = MockDocumentation.Sections;
        var checkpoint = await run.CheckpointAsync<DocumentationCheckpoint>();
        var done = checkpoint?.SectionsDone ?? new List<string>();
        var parts = checkpoint?.Parts ?? new List<string>();
        if (done.Count > 0 && done.Count == parts.Count)
        {
            run.Resumed = true;
            run.CheckpointNote = $"Resumed from heartbeat checkpoint of attempt {run.Attempt - 1}: {done.Count}/{sections.Length} sections reused ({string.Join(", ", done)})";
            ConsoleLog.Warn($"↻ Documentation Agent · attempt {run.Attempt} · {run.CheckpointNote}");
        }
        else
        {
            done = new List<string>();
            parts = new List<string>();
            ConsoleLog.Info($"▶ Documentation Agent · attempt {run.Attempt} · {llm.Label}");
        }

        run.Sticky = Checkpoint(done, parts);
        await run.ChaosBeforeWorkAsync();
        var prompt = PromptLibrary.Load("documentation_agent");
        var gate = new object();
        var remaining = sections.Select((s, i) => (s.Key, s.Title, Index: i)).Where(s => !done.Contains(s.Key)).ToList();

        // Mock mode writes sections one by one; with a real model up to three sections are written concurrently.
        // Either way each finished section is checkpointed in the heartbeat details as soon as it exists.
        using var throttle = new SemaphoreSlim(llm.IsMock ? 1 : 3);
        var context = llm.IsMock ? null : JsonSerializer.Serialize(
            new
            {
                title = input.Title,
                requirements = input.Requirements,
                design = input.Design,
                final_review = input.FinalReview,
                approval = input.Approval,
                iterations = input.Iterations,
                azure_checks = input.Grounding,
                policy_check = input.PolicyCheck,
                human_decision = input.HumanDecision,
            },
            TemporalJson.Options);

        async Task WriteSectionAsync((string Key, string Title, int Index) section)
        {
            await throttle.WaitAsync(run.CancellationToken);
            try
            {
                string markdown;
                if (llm.IsMock)
                {
                    await run.ThinkAsync($"Writing '{section.Title}'", section.Index + 1, sections.Length, 1.6);
                    markdown = MockDocumentation.Section(section.Key, input);
                    run.AddEstimatedUsage(prompt.Length + 6000, markdown.Length);
                }
                else
                {
                    var user = $"{{\"section\": \"{section.Key}\", \"context\": {context}}}";
                    var result = await chat.CompleteJsonAsync(
                        prompt,
                        user,
                        "doc_section",
                        () => run.Heartbeat($"Writing sections with {llm.Model}", done.Count + 1, sections.Length),
                        run.CancellationToken);
                    lock (gate)
                    {
                        run.AddUsage(result.InputTokens, result.OutputTokens);
                    }

                    markdown = result.Json["markdown"]?.GetValue<string>()
                               ?? throw new ApplicationFailureException("Model output had no 'markdown' property", errorType: "InvalidModelOutputError");
                }

                lock (gate)
                {
                    done.Add(section.Key);
                    parts.Add(markdown.Trim() + "\n");
                    run.Sticky = Checkpoint(done, parts);
                    run.Heartbeat($"'{section.Title}' complete", done.Count, sections.Length);
                }

                ConsoleLog.Dim($"   · section '{section.Title}' written [checkpointed {done.Count}/{sections.Length}]");
            }
            finally
            {
                throttle.Release();
            }
        }

        await Task.WhenAll(remaining.Select(WriteSectionAsync));

        // Reassemble in document order (sections may have finished out of order).
        var ordered = sections.Select(s => done.IndexOf(s.Key)).Where(i => i >= 0).Select(i => parts[i]);
        var document = MockDocumentation.Header(input) + "\n" + string.Join("\n", ordered);
        var mermaidMatch = Regex.Match(document, "```mermaid\\s*(.*?)```", RegexOptions.Singleline);
        run.ChaosAfterWork();
        var result2 = new ArchitectureDocument
        {
            Title = input.Title,
            Markdown = document,
            Mermaid = mermaidMatch.Success ? mermaidMatch.Groups[1].Value.Trim() : MermaidBuilder.Build(input.Design),
            Sections = sections.Select(s => s.Title).ToList(),
            WordCount = Regex.Matches(document, "\\b[\\w'-]+\\b").Count,
            AgentMeta = run.Meta(),
        };
        ConsoleLog.Ok($"✔ Documentation Agent · {result2.Sections.Count} sections, {result2.WordCount:N0} words");
        return result2;
    }

    private static Dictionary<string, object?> Checkpoint(List<string> done, List<string> parts) => new()
    {
        ["sections_done"] = done.ToList(),
        ["parts"] = parts.ToList(),
    };
}

public sealed class DocumentationCheckpoint
{
    public List<string> SectionsDone { get; set; } = new();
    public List<string> Parts { get; set; } = new();
}

internal static class LlmJson
{
    public static T Deserialize<T>(System.Text.Json.Nodes.JsonObject json)
        where T : class
    {
        try
        {
            return json.Deserialize<T>(TemporalJson.Options)
                   ?? throw new ApplicationFailureException($"Model output could not be mapped to {typeof(T).Name}", errorType: "InvalidModelOutputError");
        }
        catch (JsonException ex)
        {
            throw new ApplicationFailureException($"Model output did not match the {typeof(T).Name} schema: {ex.Message}", errorType: "InvalidModelOutputError");
        }
    }
}
