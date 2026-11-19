# Real-Time Card Fraud Scoring

A digital bank needs to score every card transaction for fraud in real time, before the authorization
decision is returned to the card network.

Capabilities:
- Ingest card authorization events from the card processor as a real-time stream
- Score each transaction with an ML model plus a rules engine in under 50 ms
- Stream approve / decline / step-up decisions back to the authorization switch
- Fraud analysts investigate flagged transactions in a case management UI
- Retrain the models weekly using historical transactions and analyst outcomes

Non-functional expectations:
- 99.99% availability, active-active across two Azure regions
- 8,000 transactions per second sustained, 20,000 per second at peak
- PCI DSS applies; data encrypted at rest with customer-managed keys
- p99 latency under 50 ms end to end
- RPO 0 minutes (no data loss), RTO 5 minutes
