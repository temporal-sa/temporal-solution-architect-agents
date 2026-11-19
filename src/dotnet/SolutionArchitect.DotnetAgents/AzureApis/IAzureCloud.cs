using SolutionArchitect.Contracts;

namespace SolutionArchitect.DotnetAgents.AzureApis;

/// <summary>
/// Every call the pipeline makes into Azure goes through this interface. The demo ships
/// <see cref="MockAzureCloud"/>, so it runs without a subscription. To use a real subscription, implement
/// this interface and register it in Program.cs. Nothing else changes: the workflows only see the
/// <c>azure_*</c> Activities, and Temporal applies the same retries, timeouts and visibility to real
/// Azure calls as it does to the mock.
///
/// <list type="bullet">
/// <item><see cref="CheckRegionAvailabilityAsync"/>: resource provider locations
///   (<c>GET /subscriptions/{id}/providers/{namespace}</c>), <c>Microsoft.Compute/skus</c> and the
///   Azure OpenAI model catalog per region.</item>
/// <item><see cref="EstimateCostAsync"/>: the public Azure Retail Prices API
///   (<c>https://prices.azure.com/api/retail/prices</c>), which needs no credentials.</item>
/// <item><see cref="EvaluatePolicyAsync"/>: Azure Policy Insights <c>checkPolicyRestrictions</c>, or a what-if
///   deployment of the generated Bicep against the landing-zone management group.</item>
/// <item><see cref="PublishDocumentAsync"/>: Azure Blob Storage (Azure.Storage.Blobs with DefaultAzureCredential),
///   or SharePoint / Azure DevOps Wiki.</item>
/// </list>
/// </summary>
public interface IAzureCloud
{
    /// <summary>Shown in the UI and recorded on every result, for example "mock-azure".</summary>
    string Source { get; }

    Task<RegionCheckResult> CheckRegionAvailabilityAsync(ArchitectureDesign design, RequirementsDocument? requirements, CancellationToken cancellationToken);

    Task<CostEstimate> EstimateCostAsync(ArchitectureDesign design, RequirementsDocument? requirements, CancellationToken cancellationToken);

    Task<PolicyCheckResult> EvaluatePolicyAsync(
        ArchitectureDesign design, RequirementsDocument? requirements, int round, bool simulateViolation, CancellationToken cancellationToken);

    Task<PublishResult> PublishDocumentAsync(PublishInput input, CancellationToken cancellationToken);
}
