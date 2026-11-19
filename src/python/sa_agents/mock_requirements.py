"""Deterministic, rule-based Requirements Agent used when LLM_PROVIDER=mock.

It turns free-text business input into a structured RequirementsDocument by detecting capabilities,
quality attributes and architectural signals ("tags"). The same input always yields the same output,
which keeps demo runs repeatable and makes Activity retries idempotent.
"""

from __future__ import annotations

import re

from .models import (
    AvailabilityProfile,
    Requirement,
    RequirementsDocument,
    ScaleProfile,
    SecurityProfile,
)

# Phases shown in heartbeats / the demo UI while the agent "thinks".
PHASES = [
    "Parsing business input",
    "Extracting functional capabilities",
    "Classifying quality attributes",
    "Deriving availability, DR and scale targets",
    "Assessing security & compliance obligations",
    "Recording constraints, assumptions and open questions",
]

TAG_RULES: list[tuple[str, str]] = [
    ("pci", r"\bpci\b"),
    ("hipaa", r"hipaa|\bphi\b"),
    ("pii", r"\bpii\b|personal data|personally identifiable|gdpr|\bphi\b"),
    ("event_streaming", r"stream|telemetry|event hub|kafka|\bingest"),
    ("iot", r"\biot\b|sensor|device"),
    ("ai", r"\bai\b|\bllm\b|\bgpt|openai|\brag\b|foundry|copilot|assistant|grounded"),
    ("ml", r"\bml\b|machine learning|retrain"),
    ("analytics", r"dashboard|report|analytics|power bi"),
    ("internal", r"internal only|\bemployees\b|intranet|no public endpoints"),
    ("mobile", r"\bmobile\b"),
    ("legacy_integration", r"on-prem|\berp\b|mainframe|\bsap\b|legacy|pharmacy management system"),
    ("cost_sensitive", r"budget|cost guardrail|cost-efficient|\$\d"),
    ("notifications", r"notif|\bsms\b|\bemail\b|\bpush\b|\balert"),
    ("long_running_process", r"lifecycle|up to \d+ (hours|days)|work queue|approv|workflow|case management"),
    ("burst_scale", r"black friday|burst|spike|seasonal|\d+x (normal|load)"),
    ("multi_region", r"region(al)? (loss|outage|failure)|loss of an azure region|multi-region|active-active"
                     r"|two azure regions|across (two|multiple) regions|geo-redundan"),
    ("cmk", r"customer-managed key"),
    ("data_residency", r"stay in [\w\s]*regions|data residency|sovereign"),
    ("partition_required", r"partition"),
    ("long_retention", r"\bretain|retention|\d+ years"),
    ("teams", r"microsoft teams"),
    ("global", r"\bglobal\b|worldwide|international|multiple countries"),
    ("batch", r"nightly|\bbatch\b|\betl\b|weekly"),
]

FR_CATEGORY_RULES: list[tuple[str, str]] = [
    ("devices", r"device|sensor|provision|over-the-air"),
    ("notifications", r"notif|\bsms\b|\bemail\b|\bpush\b|\balert"),
    ("analytics", r"dashboard|report|analytics"),
    ("data", r"history|\bretain|retention|feedback|records"),
    ("streaming", r"stream|ingest|telemetry"),
    ("ai", r"\bai\b|assistant|answers|grounded|\bml\b|model|\bscore"),
    ("workflow", r"approv|review|work queue|case management|investigate|bopis|pickup"),
    ("integration", r"integrat|\berp\b|on-prem|clearinghouse|third-party|gateway|processor|switch|index"),
]

NFR_CATEGORY_RULES: list[tuple[str, str]] = [
    ("responsible_ai", r"responsible ai|content filter|prompt"),
    ("compliance", r"\bpci\b|hipaa|\bphi\b|gdpr|complian|audit|regulat|stay in|residency"),
    ("availability", r"availab|uptime|\b99\.\d+\s*%"),
    ("dr", r"\brto\b|\brpo\b|disaster|failover|region(al)? (loss|outage)|loss of an azure region"),
    ("performance", r"latency|\bp9\d\b|\d+\s*ms\b|response time"),
    ("resilience", r"offline|buffer|replay|intermittent|bursty"),
    ("cost", r"budget|cost|\$\d|per month"),
    ("scalability", r"peak|concurrent|per second|per minute|\btps\b|\busers\b|scale|load|partition"),
    ("security", r"secur|encrypt|entra|sso|private|public endpoint|\bpii\b|identity|keys"),
    ("workflow", r"\d+ (hours|days)|long-running|waiting on"),
    ("data", r"retain|retention|storage|archive"),
]

CAPABILITY_VERBS = r"\b(can|must|should|need|needs|allow|allows|support|supports|enable|provide|provides|integrate|" \
                   r"ingest|score|detect|retain|index|capture|trigger|triggers|manage|stream|verify|verified|view|get)\b"


def _match_category(text: str, rules: list[tuple[str, str]], default: str) -> str:
    low = text.lower()
    for category, pattern in rules:
        if re.search(pattern, low):
            return category
    return default


def _sections(text: str) -> tuple[list[str], list[str], list[str]]:
    """Split the input into (functional bullets, non-functional bullets, free sentences)."""
    functional: list[str] = []
    non_functional: list[str] = []
    prose: list[str] = []
    mode = "prose"
    for raw in text.splitlines():
        line = raw.strip()
        if not line or line.startswith("# "):
            continue
        low = line.lower().rstrip(":")
        if re.match(r"^(non[- ]functional|nfr|quality|constraints|non-functional expectations)", low):
            mode = "nfr"
            continue
        if re.match(r"^(capabilities|functional|features|requirements|user stories)", low):
            mode = "fr"
            continue
        if line.startswith(("- ", "* ", "• ")) or re.match(r"^\d+[.)] ", line):
            item = re.sub(r"^([-*•]|\d+[.)])\s+", "", line).strip()
            (non_functional if mode == "nfr" else functional).append(item)
        else:
            prose.append(line)
    return functional, non_functional, prose


def _sentences(prose: list[str]) -> list[str]:
    joined = " ".join(prose)
    return [s.strip() for s in re.split(r"(?<=[.!?])\s+", joined) if s.strip()]


def _parse_sla(text: str) -> tuple[str, int]:
    m = re.search(r"(\d{2}(?:\.\d{1,3})?)\s*%\s*(availability|uptime|available)?", text, re.I)
    if not m:
        return "", 0
    value = m.group(1)
    whole, _, frac = value.partition(".")
    basis_points = int(whole) * 100 + int((frac + "00")[:2])
    return f"{value}%", basis_points


def _parse_minutes(label: str, text: str) -> int:
    m = re.search(label + r"\D{0,12}?(\d+)\s*(minutes?|mins?|hours?|hrs?|h\b|m\b)?", text, re.I)
    if not m:
        return -1
    value = int(m.group(1))
    unit = (m.group(2) or "minutes").lower()
    return value * 60 if unit.startswith("h") else value


def _parse_latency_ms(text: str) -> int:
    m = re.search(r"(?:under|below|<|less than|within)\s*(\d+)\s*ms", text, re.I)
    return int(m.group(1)) if m else -1


def _first(pattern: str, text: str) -> str:
    m = re.search(pattern, text, re.I)
    return m.group(0).strip() if m else ""


def _line_with(pattern: str, text: str) -> str:
    for raw in text.splitlines():
        if re.search(pattern, raw, re.I):
            return re.sub(r"^([-*•]|\d+[.)])\s+", "", raw.strip()).rstrip(".")
    return ""


def _summarize(title: str, first_sentence: str) -> str:
    if first_sentence:
        return first_sentence if len(first_sentence) < 260 else first_sentence[:257] + "..."
    return f"Solution architecture for {title}."


def analyze(request_id: str, title: str, business_input: str) -> RequirementsDocument:
    text = business_input.strip()
    low = text.lower()
    if not title:
        heading = next((line[2:].strip() for line in text.splitlines() if line.startswith("# ")), "")
        title = heading or "Untitled workload"

    fr_items, nfr_items, prose = _sections(text)
    sentences = _sentences(prose)
    if not fr_items:  # free-form input: treat capability-like sentences as functional requirements
        fr_items = [s for s in sentences if re.search(CAPABILITY_VERBS, s, re.I)][:8]

    # ---- tags -------------------------------------------------------------------------------
    tags: list[str] = [tag for tag, pattern in TAG_RULES if re.search(pattern, low)]
    sla_text, sla_bp = _parse_sla(text)
    rto = _parse_minutes(r"\brto\b", text)
    rpo = _parse_minutes(r"\brpo\b", text)
    latency = _parse_latency_ms(text)
    if sla_bp >= 9995 or re.search(r"24x7|always[- ]on|active-active", low):
        tags.append("high_availability")
    if sla_bp >= 9999 or "mission-critical" in low or "mission critical" in low:
        tags.append("mission_critical")
    if 0 <= latency <= 100 or "ultra-low latency" in low:
        tags.append("low_latency")
    if 0 <= rpo <= 15:
        tags.append("strict_rpo")
    if {"pci", "hipaa"} & set(tags) or re.search(r"gdpr|\bsox\b", low):
        tags.append("regulated")
    tags = sorted(set(tags))

    # ---- functional ---------------------------------------------------------------------------
    functional = [
        Requirement(
            id=f"FR-{i:02d}",
            kind="functional",
            category=_match_category(item, FR_CATEGORY_RULES, "application"),
            text=item.rstrip("."),
            priority="must" if i <= 4 else "should",
            source="input",
        )
        for i, item in enumerate(fr_items, start=1)
    ]

    # ---- non-functional -----------------------------------------------------------------------
    non_functional: list[Requirement] = []

    def add_nfr(category: str, text_: str, source: str, priority: str = "must") -> None:
        non_functional.append(
            Requirement(
                id=f"NFR-{len(non_functional) + 1:02d}",
                kind="non_functional",
                category=category,
                text=text_.rstrip("."),
                priority=priority,
                source=source,
            )
        )

    for item in nfr_items:
        add_nfr(_match_category(item, NFR_CATEGORY_RULES, "general"), item, "input")
    if not nfr_items:
        for s in sentences:
            category = _match_category(s, NFR_CATEGORY_RULES, "")
            if category and category not in {r.category for r in non_functional}:
                add_nfr(category, s, "input")

    present = {r.category for r in non_functional}
    if "security" not in present:
        add_nfr("security", "Authenticate users with Microsoft Entra ID and encrypt all data in transit (TLS 1.2+) "
                            "and at rest", "derived")
    if "observability" not in present:
        add_nfr("observability", "Provide end-to-end monitoring, SLO-based alerting and distributed tracing "
                                 "across all components", "derived", "should")
    if "ai" in tags and "responsible_ai" not in present:
        add_nfr("responsible_ai", "Apply content filtering, prompt-injection defenses and PII redaction to all "
                                  "model interactions", "derived")
    if "dr" not in present and (rto >= 0 or rpo >= 0 or "multi_region" in tags):
        add_nfr("dr", "Recover from a regional outage within the agreed RTO / RPO", "derived")

    # ---- profiles -----------------------------------------------------------------------------
    compliance = [label for tag, label in
                  (("pci", "PCI DSS"), ("hipaa", "HIPAA"), ("pii", "Privacy / PII protection"))
                  if tag in tags]
    if "regulated" in tags and not compliance:
        compliance.append("Industry regulatory obligations")
    if "data_residency" in tags:
        compliance.append("Data residency")
    classification = ("restricted" if {"pci", "hipaa"} & set(tags)
                      else "confidential" if {"pii", "regulated"} & set(tags) else "internal")
    security = SecurityProfile(
        compliance=compliance,
        data_classification=classification,
        identity="Microsoft Entra ID (workforce)" if "internal" in tags
        else "Microsoft Entra External ID (customers) + Entra ID (staff)",
        network_isolation=bool({"internal", "regulated", "data_residency"} & set(tags)),
        encryption="Customer-managed keys at rest, TLS 1.2+ in transit" if "cmk" in tags
        else "Platform-managed keys at rest, TLS 1.2+ in transit",
        notes=[n for n, cond in (
            ("Minimize PCI scope: tokenize card data at the gateway", "pci" in tags),
            ("Every PHI access must be audited", "hipaa" in tags),
            ("No public endpoints", "internal" in tags),
        ) if cond],
    )
    availability = AvailabilityProfile(
        target_sla=sla_text or "99.9% (assumed)",
        sla_basis_points=sla_bp or 9990,
        rto_minutes=rto,
        rpo_minutes=rpo,
        multi_region="multi_region" in tags or "mission_critical" in tags,
        notes=_first(r"(during|between) [^.;\n]+", text),
    )
    scale = ScaleProfile(
        users=_first(r"[\d,.]+\s*(million|thousand|k)?\s*(concurrent\s+)?(users|patients|employees|customers|stores|sensors|devices)", text),
        peak_load=_first(r"[\d,.]+\s*(orders|transactions|requests|events|messages)\s*(per|/)\s*(second|minute|sec|min)", text)
        or _line_with(r"\bpeak\b", text),
        latency_target=f"< {latency} ms" if latency >= 0 else "",
        data_volume=_first(r"(retain|retention)[^.;\n]*", text),
    )

    constraints: list[str] = []
    for line in fr_items + nfr_items + sentences:
        l2 = line.lower()
        if re.search(r"must never|must stay|existing|only|no public|budget|stay in|on-prem", l2):
            constraints.append(line.rstrip("."))
    constraints.append("Target platform is Microsoft Azure")

    integrations = [label for label, pattern in (
        ("On-premises ERP", r"\berp\b"),
        ("Payment gateway", r"payment gateway"),
        ("Pharmacy management system (on-premises)", r"pharmacy management system"),
        ("Insurance clearinghouse API", r"clearinghouse"),
        ("Card processor / authorization switch", r"card processor|authorization switch"),
        ("SharePoint / Confluence", r"sharepoint|confluence"),
        ("Microsoft Teams", r"microsoft teams"),
    ) if re.search(pattern, low)]

    assumptions = [
        "Microsoft Entra ID is the enterprise identity provider",
        "Primary deployment in a single Azure geography unless stated otherwise",
        "Existing CI/CD tooling (GitHub or Azure DevOps) can be used",
    ]
    if sla_bp == 0:
        assumptions.append("No availability target was given; 99.9% is assumed")
    if "ai" in tags:
        assumptions.append("Azure OpenAI models are available in the chosen region via Microsoft Foundry")

    open_questions = []
    if rto < 0 and rpo < 0:
        open_questions.append("What RTO / RPO does the business require?")
    if not scale.peak_load:
        open_questions.append("What is the expected peak load and growth over three years?")
    if "legacy_integration" in tags:
        open_questions.append("What protocols and change windows apply to the on-premises systems?")
    if not compliance:
        open_questions.append("Are there regulatory or data-classification constraints?")

    workload_type = (
        "IoT telemetry & event processing" if "iot" in tags else
        "Generative AI / retrieval-augmented application" if "ai" in tags else
        "Real-time event processing" if "event_streaming" in tags and "low_latency" in tags else
        "Transactional business-process platform" if "long_running_process" in tags else
        "Cloud-native web application"
    )

    return RequirementsDocument(
        request_id=request_id,
        title=title,
        summary=_summarize(title, sentences[0] if sentences else ""),
        workload_type=workload_type,
        functional=functional,
        non_functional=non_functional,
        constraints=list(dict.fromkeys(constraints)),
        assumptions=assumptions,
        open_questions=open_questions,
        integrations=integrations,
        availability=availability,
        security=security,
        scale=scale,
        tags=tags,
    )
