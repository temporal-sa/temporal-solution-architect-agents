"""Data contracts shared with the .NET workflow.

These dataclasses are serialized by Temporal's default JSON converter. Field names are snake_case and the
.NET side uses ``JsonNamingPolicy.SnakeCaseLower``, so the same JSON shape flows between languages without
any custom converter. Rules that keep the contract robust across languages:

* every field has a default (missing JSON keys simply fall back to the default),
* only str / int / bool / list / nested dataclasses are used (no floats, no datetimes, no enums),
* .NET omits null values, Python ignores unknown keys.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from typing import Optional


# --------------------------------------------------------------------------------------------- run settings
@dataclass
class TransientFailure:
    """Chaos setting: make an agent fail its first ``attempts`` attempts with ``kind``."""

    agent: str = ""  # requirements | architect | waf_review | approval | documentation
    kind: str = "rate_limit"  # rate_limit | timeout | invalid_output
    attempts: int = 1


@dataclass
class AgentSettings:
    latency_scale_pct: int = 100  # 100 = normal mock "thinking" time, 50 = twice as fast
    failures: list[TransientFailure] = field(default_factory=list)


@dataclass
class AgentMeta:
    agent: str = ""
    display_name: str = ""
    language: str = "python"
    provider: str = "mock"
    model: str = ""
    worker_identity: str = ""
    attempt: int = 1
    duration_ms: int = 0
    input_tokens: int = 0
    output_tokens: int = 0
    est_cost_micro_usd: int = 0
    resumed_from_checkpoint: bool = False
    checkpoint_note: str = ""
    notes: list[str] = field(default_factory=list)


# --------------------------------------------------------------------------------------------- requirements
@dataclass
class Requirement:
    id: str = ""
    kind: str = "functional"  # functional | non_functional
    category: str = "application"
    text: str = ""
    priority: str = "must"  # must | should | could
    source: str = "derived"  # input | derived


@dataclass
class AvailabilityProfile:
    target_sla: str = ""
    sla_basis_points: int = 0  # 9995 == 99.95 %
    rto_minutes: int = -1  # -1 == not specified
    rpo_minutes: int = -1
    multi_region: bool = False
    notes: str = ""


@dataclass
class SecurityProfile:
    compliance: list[str] = field(default_factory=list)
    data_classification: str = "internal"
    identity: str = "Microsoft Entra ID"
    network_isolation: bool = False
    encryption: str = "TLS 1.2+ in transit, platform-managed keys at rest"
    notes: list[str] = field(default_factory=list)


@dataclass
class ScaleProfile:
    users: str = ""
    peak_load: str = ""
    latency_target: str = ""
    data_volume: str = ""


@dataclass
class RequirementsAgentInput:
    request_id: str = ""
    title: str = ""
    business_input: str = ""
    agent_settings: AgentSettings = field(default_factory=AgentSettings)


@dataclass
class RequirementsDocument:
    request_id: str = ""
    title: str = ""
    summary: str = ""
    workload_type: str = ""
    functional: list[Requirement] = field(default_factory=list)
    non_functional: list[Requirement] = field(default_factory=list)
    constraints: list[str] = field(default_factory=list)
    assumptions: list[str] = field(default_factory=list)
    open_questions: list[str] = field(default_factory=list)
    integrations: list[str] = field(default_factory=list)
    availability: AvailabilityProfile = field(default_factory=AvailabilityProfile)
    security: SecurityProfile = field(default_factory=SecurityProfile)
    scale: ScaleProfile = field(default_factory=ScaleProfile)
    tags: list[str] = field(default_factory=list)
    agent_meta: AgentMeta = field(default_factory=AgentMeta)


# --------------------------------------------------------------------------------------------- design (produced by .NET)
@dataclass
class DesignComponent:
    key: str = ""
    name: str = ""
    service: str = ""
    layer: str = ""
    sku: str = ""
    purpose: str = ""
    serves: list[str] = field(default_factory=list)
    addresses: list[str] = field(default_factory=list)


@dataclass
class DataFlow:
    source: str = ""
    target: str = ""
    label: str = ""


@dataclass
class DesignDecision:
    id: str = ""
    title: str = ""
    decision: str = ""
    rationale: str = ""
    alternatives: list[str] = field(default_factory=list)
    related_findings: list[str] = field(default_factory=list)


@dataclass
class ArchitectureDesign:
    request_id: str = ""
    version: int = 1
    round: int = 1
    iteration: int = 1
    title: str = ""
    summary: str = ""
    pattern: str = ""
    primary_region: str = ""
    secondary_region: str = ""
    components: list[DesignComponent] = field(default_factory=list)
    data_flows: list[DataFlow] = field(default_factory=list)
    decisions: list[DesignDecision] = field(default_factory=list)
    practices: list[str] = field(default_factory=list)
    changes_from_previous: list[str] = field(default_factory=list)
    addressed_findings: list[str] = field(default_factory=list)
    est_monthly_cost_usd: int = 0
    agent_meta: AgentMeta = field(default_factory=AgentMeta)


# --------------------------------------------------------------------------------------------- Azure checks (mocked, .NET)
@dataclass
class RegionServiceCheck:
    component_key: str = ""
    service: str = ""
    region: str = ""
    available: bool = True
    zone_redundant: bool = True
    note: str = ""


@dataclass
class RegionCheckResult:
    design_version: int = 0
    primary_region: str = ""
    secondary_region: str = ""
    all_available: bool = True
    checks: list[RegionServiceCheck] = field(default_factory=list)
    warnings: list[str] = field(default_factory=list)
    source: str = ""


@dataclass
class CostLineItem:
    component_key: str = ""
    service: str = ""
    sku: str = ""
    region: str = ""
    monthly_usd: int = 0
    note: str = ""


@dataclass
class CostEstimate:
    design_version: int = 0
    currency: str = "USD"
    monthly_total_usd: int = 0
    line_items: list[CostLineItem] = field(default_factory=list)
    assumptions: list[str] = field(default_factory=list)
    source: str = ""


@dataclass
class AzureGrounding:
    design_version: int = 0
    region_check: Optional[RegionCheckResult] = None
    cost_estimate: Optional[CostEstimate] = None


# --------------------------------------------------------------------------------------------- WAF review
@dataclass
class WafFinding:
    id: str = ""
    pillar: str = ""
    severity: str = "medium"  # high | medium | low
    title: str = ""
    recommendation: str = ""
    rationale: str = ""
    practice: str = ""  # mock practice key that resolves the finding (empty in LLM mode)


@dataclass
class PillarScore:
    pillar: str = ""
    score: int = 100
    summary: str = ""
    findings_count: int = 0


@dataclass
class WafReviewInput:
    request_id: str = ""
    iteration: int = 1
    pass_score: int = 85
    requirements: RequirementsDocument = field(default_factory=RequirementsDocument)
    design: ArchitectureDesign = field(default_factory=ArchitectureDesign)
    grounding: Optional[AzureGrounding] = None
    agent_settings: AgentSettings = field(default_factory=AgentSettings)


@dataclass
class WafReview:
    request_id: str = ""
    design_version: int = 1
    iteration: int = 1
    overall_score: int = 0
    pass_score: int = 85
    verdict: str = "needs_revision"  # approved | needs_revision
    summary: str = ""
    pillar_scores: list[PillarScore] = field(default_factory=list)
    findings: list[WafFinding] = field(default_factory=list)
    resolved_since_previous: list[str] = field(default_factory=list)
    agent_meta: AgentMeta = field(default_factory=AgentMeta)


Checkpoint = Optional[dict]
