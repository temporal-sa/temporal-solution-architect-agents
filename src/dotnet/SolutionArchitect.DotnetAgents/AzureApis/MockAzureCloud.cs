using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SolutionArchitect.Contracts;

namespace SolutionArchitect.DotnetAgents.AzureApis;

/// <summary>
/// Deterministic stand-in for the Azure APIs the pipeline would call. It needs no subscription or network:
/// a small service and region catalog answers availability and price questions, and a handful of
/// landing-zone policies are evaluated against the design. All numbers are indicative and every result is
/// labelled "mock-azure", so nobody mistakes it for a real quote or a real compliance scan.
/// Swap in a real implementation of <see cref="IAzureCloud"/> to call Azure.
/// </summary>
public sealed class MockAzureCloud : IAzureCloud
{
    public string Source => "mock-azure";

    /// <summary>Simulated API latency per call (seconds, before the run's latency scale is applied).</summary>
    public static double LatencySeconds(string activity) => activity switch
    {
        ActivityNames.AzureRegionCheck => 0.8,
        ActivityNames.AzureCostEstimate => 1.2,
        ActivityNames.AzurePolicyCheck => 1.4,
        _ => 0.6,
    };

    // ------------------------------------------------------------------------------------ catalog
    private sealed record Region(string Name, string Display, string Geography, bool Zones, double PriceFactor);

    /// <summary>Kind: "database" | "data" | "" (anything else).</summary>
    private sealed record ServiceInfo(
        string Family, string[] Keywords, int MonthlyUsd, bool Global = false, bool External = false, string Kind = "", string[]? UnavailableIn = null);

    private static readonly Region[] Regions =
    {
        new("eastus", "East US", "us", true, 1.00),
        new("eastus2", "East US 2", "us", true, 1.00),
        new("centralus", "Central US", "us", true, 1.02),
        new("northcentralus", "North Central US", "us", false, 1.02),
        new("southcentralus", "South Central US", "us", true, 1.02),
        new("westcentralus", "West Central US", "us", false, 1.04),
        new("westus", "West US", "us", false, 1.04),
        new("westus2", "West US 2", "us", true, 1.00),
        new("westus3", "West US 3", "us", true, 1.00),
        new("canadacentral", "Canada Central", "canada", true, 1.06),
        new("canadaeast", "Canada East", "canada", false, 1.06),
        new("northeurope", "North Europe", "europe", true, 1.06),
        new("westeurope", "West Europe", "europe", true, 1.08),
        new("swedencentral", "Sweden Central", "europe", true, 1.05),
        new("francecentral", "France Central", "europe", true, 1.08),
        new("germanywestcentral", "Germany West Central", "europe", true, 1.10),
        new("uksouth", "UK South", "uk", true, 1.08),
        new("ukwest", "UK West", "uk", false, 1.08),
        new("australiaeast", "Australia East", "apac", true, 1.12),
        new("southeastasia", "Southeast Asia", "apac", true, 1.10),
        new("japaneast", "Japan East", "apac", true, 1.12),
        new("centralindia", "Central India", "apac", true, 1.05),
        new("brazilsouth", "Brazil South", "latam", true, 1.25),
    };

    private static readonly string[] AllowedGeographies = { "us", "canada", "europe", "uk" };

    private static readonly string[] NoAiRegions = { "centralus", "westus", "northcentralus", "westcentralus", "canadaeast", "ukwest" };

    /// <summary>Matched in order against the component's service name first, then its display name.</summary>
    private static readonly ServiceInfo[] Catalog =
    {
        new("Secondary region", new[] { "secondary region", "paired region", "failover region", "standby region" }, 0, Global: true),
        new("Azure OpenAI", new[] { "openai" }, 6000, UnavailableIn: NoAiRegions),
        new("Azure AI Content Safety", new[] { "content safety" }, 500, UnavailableIn: NoAiRegions),
        new("Azure AI Search", new[] { "ai search", "cognitive search" }, 2900, Kind: "data"),
        new("Azure AI Document Intelligence", new[] { "document intelligence", "form recognizer" }, 600),
        new("Azure Machine Learning", new[] { "machine learning" }, 3500),
        new("Microsoft Foundry", new[] { "foundry" }, 300),
        new("Temporal Cloud", new[] { "temporal" }, 2000, External: true),
        new("Azure Front Door", new[] { "front door" }, 1200, Global: true),
        new("Azure CDN", new[] { "cdn" }, 300, Global: true),
        new("Azure Traffic Manager", new[] { "traffic manager" }, 50, Global: true),
        new("Azure WAF policy", new[] { "web application firewall" }, 600),
        new("Azure Application Gateway", new[] { "application gateway", "app gateway" }, 900),
        new("Azure Firewall", new[] { "azure firewall" }, 1800),
        new("Azure DDoS Protection", new[] { "ddos" }, 2950),
        new("Azure API Management", new[] { "api management", "apim" }, 2800),
        new("Azure Kubernetes Service", new[] { "kubernetes", "aks" }, 9500),
        new("Azure Container Apps", new[] { "container apps" }, 4200),
        new("Azure Container Registry", new[] { "container registry" }, 170),
        new("Azure Container Instances", new[] { "container instances" }, 300),
        new("Azure Static Web Apps", new[] { "static web app" }, 10),
        new("Azure Functions", new[] { "functions" }, 600),
        new("Azure App Service", new[] { "app service", "web app" }, 1100),
        new("Azure Virtual Machines", new[] { "virtual machine" }, 1400),
        new("Azure Batch", new[] { "azure batch" }, 800),
        new("Azure Cosmos DB", new[] { "cosmos" }, 5200, Kind: "database"),
        new("Azure Synapse Analytics", new[] { "synapse" }, 5000, Kind: "data"),
        new("Azure Database for PostgreSQL", new[] { "postgres" }, 2400, Kind: "database"),
        new("Azure Database for MySQL", new[] { "mysql" }, 1800, Kind: "database"),
        new("Azure SQL", new[] { "sql" }, 6800, Kind: "database"),
        new("Azure Cache for Redis", new[] { "redis" }, 1900, Kind: "data"),
        new("Azure Health Data Services", new[] { "health data services", "fhir" }, 1200, Kind: "data", UnavailableIn: new[] { "westus", "northcentralus", "westcentralus" }),
        new("Azure Backup", new[] { "backup", "recovery services" }, 900),
        new("Azure Site Recovery", new[] { "site recovery" }, 600),
        new("Azure Storage", new[] { "storage", "blob", "data lake", "adls" }, 700, Kind: "data"),
        new("Azure Service Bus", new[] { "service bus" }, 1400),
        new("Azure Event Grid", new[] { "event grid" }, 150),
        new("Azure Event Hubs", new[] { "event hub" }, 2600),
        new("Azure IoT Hub Device Provisioning Service", new[] { "device provisioning" }, 300),
        new("Azure IoT Hub", new[] { "iot hub" }, 2500),
        new("Azure IoT Edge", new[] { "iot edge" }, 0, External: true),
        new("Azure Digital Twins", new[] { "digital twins" }, 400),
        new("Azure Data Explorer", new[] { "data explorer", "kusto" }, 4800, Kind: "data"),
        new("Azure Stream Analytics", new[] { "stream analytics" }, 1600),
        new("Azure Data Factory", new[] { "data factory" }, 900),
        new("Azure Databricks", new[] { "databricks" }, 6500),
        new("Microsoft Fabric", new[] { "fabric" }, 8400, Kind: "data"),
        new("Power BI", new[] { "power bi" }, 1000, Global: true),
        new("Microsoft Purview", new[] { "purview" }, 900),
        new("Azure Communication Services", new[] { "communication services" }, 900),
        new("Azure Notification Hubs", new[] { "notification hub" }, 200),
        new("Azure Logic Apps", new[] { "logic app" }, 400),
        new("Azure Bot Service", new[] { "bot service" }, 150),
        new("Azure SignalR Service", new[] { "signalr", "web pubsub" }, 500),
        new("Azure ExpressRoute", new[] { "expressroute" }, 1800),
        new("Azure VPN Gateway", new[] { "vpn gateway" }, 400),
        new("Azure Virtual WAN", new[] { "virtual wan" }, 900),
        new("Azure Private Link", new[] { "private link", "private endpoint" }, 400),
        new("Azure Bastion", new[] { "bastion" }, 140),
        new("Azure NAT Gateway", new[] { "nat gateway" }, 50),
        new("Azure DNS", new[] { "dns" }, 50, Global: true),
        new("Azure Virtual Network", new[] { "virtual network", "vnet" }, 0),
        new("Azure Key Vault", new[] { "key vault", "managed hsm" }, 150),
        new("Managed identities", new[] { "managed identit" }, 0, Global: true),
        new("Microsoft Entra ID", new[] { "entra", "active directory" }, 600, Global: true),
        new("Microsoft Defender for Cloud", new[] { "defender" }, 1500, Global: true),
        new("Microsoft Sentinel", new[] { "sentinel" }, 1200),
        new("Azure Policy", new[] { "policy", "policies" }, 0, Global: true),
        new("Azure Cost Management", new[] { "cost management", "budget" }, 0, Global: true),
        new("Azure Monitor", new[] { "monitor", "log analytics", "application insights", "app insights" }, 1600),
        new("Azure Chaos Studio", new[] { "chaos studio" }, 200),
        new("Azure Load Testing", new[] { "load testing" }, 250),
        new("CI/CD and infrastructure as code", new[] { "devops", "github", "bicep", "terraform" }, 200, Global: true),
        new("Azure Maps", new[] { "azure maps" }, 300, Global: true),
    };

    // ------------------------------------------------------------------------------------ region check
    public async Task<RegionCheckResult> CheckRegionAvailabilityAsync(
        ArchitectureDesign design, RequirementsDocument? requirements, CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();

        var result = new RegionCheckResult
        {
            DesignVersion = design.Version,
            PrimaryRegion = design.PrimaryRegion,
            SecondaryRegion = design.SecondaryRegion,
            Source = Source,
        };

        var regions = new List<(string Label, string Name, Region? Region)>();
        if (string.IsNullOrWhiteSpace(design.PrimaryRegion))
        {
            result.Warnings.Add("The design does not name a primary region.");
        }
        else
        {
            regions.Add(("primary", design.PrimaryRegion, FindRegion(design.PrimaryRegion)));
        }

        if (!string.IsNullOrWhiteSpace(design.SecondaryRegion))
        {
            var secondary = FindRegion(design.SecondaryRegion);
            if (secondary != null && secondary.Name == regions.FirstOrDefault().Region?.Name)
            {
                result.Warnings.Add($"The secondary region is the same as the primary region ({secondary.Display}), so it gives no regional resilience.");
            }
            else
            {
                regions.Add(("secondary", design.SecondaryRegion, secondary));
            }
        }

        foreach (var (label, name, region) in regions.Where(r => r.Region == null))
        {
            result.Warnings.Add($"The {label} region '{name}' is not in the mock region catalog, so availability there was not checked.");
        }

        var needsZones = requirements != null &&
                         (requirements.Availability.SlaBasisPoints >= 9990 ||
                          requirements.Tags.Contains("high_availability") || requirements.Tags.Contains("mission_critical"));
        foreach (var (label, _, region) in regions.Where(r => r.Region is { Zones: false }))
        {
            result.Warnings.Add(needsZones
                ? $"{region!.Display} ({label}) has no availability zones, so zone-redundant deployments are not possible there (target SLA {requirements!.Availability.TargetSla})."
                : $"{region!.Display} ({label}) has no availability zones.");
        }

        foreach (var component in design.Components)
        {
            var info = Match(component);
            if (info == null)
            {
                result.Checks.Add(new RegionServiceCheck
                {
                    ComponentKey = component.Key,
                    Service = ServiceName(component),
                    Region = regions.FirstOrDefault().Region?.Display ?? design.PrimaryRegion,
                    Note = "Not in the mock service catalog; assumed available",
                });
                continue;
            }

            if (info.Global || info.External)
            {
                result.Checks.Add(new RegionServiceCheck
                {
                    ComponentKey = component.Key,
                    Service = info.Family,
                    Region = "global",
                    Note = info.External ? "Not an Azure regional resource" : "Global service",
                });
                continue;
            }

            foreach (var (label, name, region) in regions)
            {
                if (region == null)
                {
                    result.Checks.Add(new RegionServiceCheck
                    {
                        ComponentKey = component.Key,
                        Service = info.Family,
                        Region = name,
                        Note = "Unknown region; not checked",
                    });
                    continue;
                }

                var available = info.UnavailableIn == null || !info.UnavailableIn.Contains(region.Name);
                result.Checks.Add(new RegionServiceCheck
                {
                    ComponentKey = component.Key,
                    Service = info.Family,
                    Region = region.Display,
                    Available = available,
                    ZoneRedundant = available && region.Zones,
                    Note = !available
                        ? $"Not offered in {region.Display}"
                        : region.Zones ? "Available; zone-redundant SKUs supported" : "Available; no availability zones in this region",
                });

                if (!available)
                {
                    var alternatives = Regions
                        .Where(r => r.Geography == region.Geography && r.Zones && (info.UnavailableIn == null || !info.UnavailableIn.Contains(r.Name)))
                        .Where(r => regions.All(x => x.Region?.Name != r.Name))
                        .Take(2)
                        .Select(r => r.Display)
                        .ToList();
                    result.Warnings.Add(
                        $"{info.Family} ({component.Name}) is not available in {region.Display}, the {label} region." +
                        (alternatives.Count > 0 ? $" Consider {string.Join(" or ", alternatives)}." : string.Empty));
                }
            }
        }

        result.AllAvailable = result.Checks.All(c => c.Available);
        return result;
    }

    // ------------------------------------------------------------------------------------ cost estimate
    public async Task<CostEstimate> EstimateCostAsync(ArchitectureDesign design, RequirementsDocument? requirements, CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();

        var primary = FindRegion(design.PrimaryRegion) ?? FindRegion("eastus2")!;
        var secondary = string.IsNullOrWhiteSpace(design.SecondaryRegion) ? null : FindRegion(design.SecondaryRegion);
        if (secondary?.Name == primary.Name)
        {
            secondary = null;
        }

        var estimate = new CostEstimate { DesignVersion = design.Version, Source = Source };
        double regional = 0;
        foreach (var component in design.Components)
        {
            var info = Match(component);
            var skuFactor = SkuFactor(component.Sku);
            double price;
            string region;
            var note = string.Empty;
            if (info == null)
            {
                price = 250 * primary.PriceFactor;
                region = primary.Display;
                note = "Not in the mock price catalog; placeholder price";
                regional += price;
            }
            else if (info.Global || info.External)
            {
                price = info.MonthlyUsd * skuFactor;
                region = "global";
                note = info.External ? "Billed outside Azure; indicative" : info.MonthlyUsd == 0 ? "No direct charge" : string.Empty;
            }
            else
            {
                price = info.MonthlyUsd * skuFactor * primary.PriceFactor;
                region = primary.Display;
                note = info.MonthlyUsd == 0 ? "No direct charge" : string.Empty;
                regional += price;
            }

            estimate.LineItems.Add(new CostLineItem
            {
                ComponentKey = component.Key,
                Service = info?.Family ?? ServiceName(component),
                Sku = component.Sku,
                Region = region,
                MonthlyUsd = Round10(price),
                Note = note,
            });
        }

        if (secondary != null)
        {
            estimate.LineItems.Add(new CostLineItem
            {
                ComponentKey = "secondary_region",
                Service = "Secondary region footprint (warm standby)",
                Sku = "60% of the regional services",
                Region = secondary.Display,
                MonthlyUsd = Round10(regional * 0.6 * secondary.PriceFactor / primary.PriceFactor),
                Note = "Scaled-down copy of the regional services, scaled up on failover",
            });
        }

        estimate.MonthlyTotalUsd = estimate.LineItems.Sum(i => i.MonthlyUsd);
        estimate.Assumptions = new List<string>
        {
            "Mock price catalog: indicative list prices, not a quote from the Azure Retail Prices API.",
            "Pay-as-you-go, 730 hours a month, no reservations, savings plans or negotiated discounts.",
            $"Regional services priced for {primary.Display}.",
            "Premium, Business Critical and PTU tiers are priced 30% above the catalog price; Basic, Consumption and Serverless tiers 65% below.",
        };
        if (secondary != null)
        {
            estimate.Assumptions.Add($"{secondary.Display} is priced as a warm standby at 60% of the regional footprint.");
        }

        if (string.IsNullOrWhiteSpace(design.PrimaryRegion) || FindRegion(design.PrimaryRegion) == null)
        {
            estimate.Assumptions.Add($"The primary region '{design.PrimaryRegion}' is not in the catalog, so East US 2 prices were used.");
        }

        return estimate;
    }

    // ------------------------------------------------------------------------------------ policy
    private const string PolicyLocations = "Allowed locations";
    private const string PolicyKeyVault = "Key Vault required for secrets and keys";
    private const string PolicyPrivate = "Public network access disabled for PaaS data services";
    private const string PolicyDiagnostics = "Diagnostic settings stream to Log Analytics";
    private const string PolicyDefender = "Microsoft Defender for Cloud plans enabled";
    private const string PolicyGeoBackup = "Geo-redundant backup for databases";
    private const string PolicyCmk = "Data services use customer-managed keys";

    public async Task<PolicyCheckResult> EvaluatePolicyAsync(
        ArchitectureDesign design, RequirementsDocument? requirements, int round, bool simulateViolation, CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();

        var tags = new HashSet<string>(requirements?.Tags ?? new List<string>());
        var regulated = tags.Contains("hipaa") || tags.Contains("pci") || tags.Contains("regulated");
        var result = new PolicyCheckResult
        {
            Round = round,
            DesignVersion = design.Version,
            Initiative = "Landing-zone baseline (mock initiative)",
            Source = Source,
            EvaluatedPolicies = new List<string> { PolicyLocations, PolicyKeyVault, PolicyPrivate, PolicyDiagnostics, PolicyDefender, PolicyGeoBackup },
        };
        var violations = result.Violations;

        foreach (var (label, name) in new[] { ("primary", design.PrimaryRegion), ("secondary", design.SecondaryRegion) })
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var region = FindRegion(name);
            if (region == null)
            {
                violations.Add(new PolicyViolation
                {
                    PolicyName = PolicyLocations,
                    Effect = "audit",
                    Message = $"The {label} region '{name}' is not a recognised Azure region.",
                    Remediation = "Use an Azure region name such as East US 2.",
                });
            }
            else if (!AllowedGeographies.Contains(region.Geography))
            {
                violations.Add(new PolicyViolation
                {
                    PolicyName = PolicyLocations,
                    Effect = "deny",
                    Message = $"{region.Display} ({label}) is outside the allowed locations (United States, Canada, Europe and UK).",
                    Remediation = "Deploy to an allowed region, for example East US 2 with Central US as the pair.",
                });
            }
        }

        if (!design.Components.Any(c => Text(c).Contains("key vault") || Text(c).Contains("managed hsm")))
        {
            violations.Add(new PolicyViolation
            {
                PolicyName = PolicyKeyVault,
                Effect = "deny",
                Message = "The design has no Azure Key Vault, so secrets, certificates and keys have no approved store.",
                Remediation = "Add Azure Key Vault and reach it with managed identities.",
                Practice = "managed_identity",
            });
        }

        var dataServices = design.Components.Where(c => Match(c)?.Kind is "data" or "database" || (Match(c) == null && c.Layer == "data")).ToList();
        if (dataServices.Count > 0 &&
            !Has(design, new[] { "private_endpoint", "private_link", "network_isolation" }, new[] { "private endpoint", "private link", "privatelink" }))
        {
            violations.Add(new PolicyViolation
            {
                PolicyName = PolicyPrivate,
                Effect = regulated ? "deny" : "audit",
                ComponentKey = dataServices[0].Key,
                Message = $"Public network access is enabled on {Names(dataServices)}" +
                          (regulated ? "; regulated workloads must not expose data services publicly." : "."),
                Remediation = "Add private endpoints (Private Link) and disable public network access.",
                Practice = "private_endpoints",
            });
        }

        if (!Has(design, new[] { "observability", "monitoring", "diagnostic" }, new[] { "log analytics", "azure monitor", "application insights" }))
        {
            violations.Add(new PolicyViolation
            {
                PolicyName = PolicyDiagnostics,
                Effect = "audit",
                Message = "No Log Analytics workspace receives diagnostic logs and metrics.",
                Remediation = "Add Azure Monitor with a Log Analytics workspace and diagnostic settings on every resource.",
                Practice = "observability",
            });
        }

        if (!Has(design, new[] { "defender" }, new[] { "defender" }))
        {
            violations.Add(new PolicyViolation
            {
                PolicyName = PolicyDefender,
                Effect = "audit",
                Message = "Microsoft Defender for Cloud plans are not enabled.",
                Remediation = "Enable Defender for Cloud plans for the services in the design.",
                Practice = "defender",
            });
        }

        var databases = design.Components.Where(c => Match(c)?.Kind == "database").ToList();
        if (databases.Count > 0 &&
            !Has(design, new[] { "geo_backup", "geo_redundan", "multi_region" },
                new[] { "geo-redundant", "geo redundant", "geo-replication", "geo replication", "gzrs", "ra-grs", "geo-backup", "geo backup", "failover group" }))
        {
            violations.Add(new PolicyViolation
            {
                PolicyName = PolicyGeoBackup,
                Effect = "audit",
                ComponentKey = databases[0].Key,
                Message = $"No geo-redundant backup is configured for {Names(databases)}.",
                Remediation = "Enable geo-redundant backup storage or geo-replication.",
                Practice = "geo_backup",
            });
        }

        if (simulateViolation)
        {
            // Demo switch (scenario option simulated_policy_violation_rounds): a deny the design cannot have avoided,
            // so the run shows a deterministic guardrail sending an otherwise-approved design back to the architect.
            result.EvaluatedPolicies.Add(PolicyCmk);
            var target = dataServices.FirstOrDefault() ?? design.Components.FirstOrDefault();
            violations.Add(new PolicyViolation
            {
                PolicyName = PolicyCmk,
                Effect = "deny",
                ComponentKey = target?.Key ?? string.Empty,
                Message = $"Data at rest in {target?.Name ?? "the data services"} is encrypted with platform-managed keys; this initiative requires customer-managed keys.",
                Remediation = "Use customer-managed keys from Key Vault (Premium or Managed HSM) for databases and storage, with automatic key rotation.",
                Practice = "key_vault_cmk",
                Simulated = true,
            });
        }

        result.Compliant = violations.All(v => v.Effect != "deny");
        return result;
    }

    // ------------------------------------------------------------------------------------ publish
    public async Task<PublishResult> PublishDocumentAsync(PublishInput input, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(input.Markdown);
        var slug = Slug(string.IsNullOrWhiteSpace(input.RequestId) ? "architecture" : input.RequestId);
        var blobName = $"{slug}/architecture-v{input.DesignVersion}.md";

        // Deterministic blob name: a retried publish overwrites the same blob, so the step is idempotent.
        var folder = DemoPaths.Combine(".run", "published");
        Directory.CreateDirectory(folder);
        var localCopy = Path.Combine(folder, $"{slug}-v{input.DesignVersion}.md");
        await File.WriteAllBytesAsync(localCopy, bytes, cancellationToken);

        return new PublishResult
        {
            Url = $"https://mockarchitecturedocs.blob.core.windows.net/architecture-docs/{blobName}",
            Container = "architecture-docs",
            BlobName = blobName,
            Bytes = bytes.Length,
            ContentSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            LocalCopy = Path.GetRelativePath(DemoPaths.RepoRoot, localCopy).Replace('\\', '/'),
            PublishedAt = DateTime.UtcNow.ToString("O"),
            Source = Source,
        };
    }

    // ------------------------------------------------------------------------------------ helpers
    private static Region? FindRegion(string name)
    {
        var key = Regex.Replace((name ?? string.Empty).ToLowerInvariant(), "[^a-z0-9]", string.Empty);
        return key.Length == 0 ? null : Regions.FirstOrDefault(r => r.Name == key);
    }

    private static ServiceInfo? Match(DesignComponent component)
    {
        var service = (component.Service ?? string.Empty).ToLowerInvariant();
        var name = (component.Name ?? string.Empty).ToLowerInvariant();
        return Catalog.FirstOrDefault(s => s.Keywords.Any(service.Contains))
               ?? Catalog.FirstOrDefault(s => s.Keywords.Any(name.Contains));
    }

    private static double SkuFactor(string sku)
    {
        var s = (sku ?? string.Empty).ToLowerInvariant();
        if (Regex.IsMatch(s, @"\b(premium|business critical|ptu|provisioned|isolated|ultra)"))
        {
            return 1.3;
        }

        return Regex.IsMatch(s, @"\b(free|developer|basic|consumption|serverless|flex|pay[- ]as[- ]you[- ]go)") ? 0.35 : 1.0;
    }

    private static bool Has(ArchitectureDesign design, string[] practiceKeys, string[] keywords)
    {
        var practices = design.Practices.Select(p => p.ToLowerInvariant().Replace('-', '_').Replace(' ', '_')).ToList();
        if (practiceKeys.Any(k => practices.Any(p => p.Contains(k))))
        {
            return true;
        }

        var text = string.Join(" ", design.Components.Select(Text)) + " " +
                   string.Join(" ", design.Decisions.Select(d => $"{d.Title} {d.Decision}")).ToLowerInvariant();
        return keywords.Any(text.Contains);
    }

    private static string Text(DesignComponent c) => $"{c.Service} {c.Name} {c.Sku} {c.Purpose}".ToLowerInvariant();

    private static string ServiceName(DesignComponent c) => string.IsNullOrWhiteSpace(c.Service) ? c.Name : c.Service;

    private static string Names(List<DesignComponent> components)
    {
        var names = components.Select(c => c.Name).Distinct().ToList();
        return names.Count <= 3 ? string.Join(", ", names) : $"{string.Join(", ", names.Take(3))} and {names.Count - 3} more";
    }

    private static int Round10(double value) => (int)(Math.Round(value / 10.0) * 10);

    private static string Slug(string text) => Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9-]+", "-").Trim('-');
}
