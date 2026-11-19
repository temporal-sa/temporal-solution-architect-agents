# Enterprise Knowledge Assistant (RAG) on Microsoft Foundry

We want an internal AI assistant that answers employee questions using our own documentation, built on
Azure OpenAI models in Microsoft Foundry.

Capabilities:
- Employees ask questions in Microsoft Teams and a web app and get grounded answers with citations
- Index SharePoint, Confluence and policy PDFs nightly, with hourly incremental updates
- Respect document-level permissions so users only see content they are allowed to access
- Capture thumbs up / down feedback and conversation analytics
- Administrators manage content sources, prompts and model versions

Non-functional expectations:
- 15,000 employees, around 800 concurrent users at peak
- 99.9% availability during business hours
- Internal only: Microsoft Entra ID single sign-on and no public endpoints
- Responsible AI: content filtering, prompt-injection defenses and PII redaction
- Cost guardrails on model token usage, with a monthly budget of $20k
