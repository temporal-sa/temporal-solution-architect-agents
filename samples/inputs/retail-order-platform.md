# Omnichannel Order Management Platform

We are a national retailer with roughly 2,400 stores and a fast-growing digital business. We need a new
order management platform on Azure that unifies web, mobile app and in-store orders so customers get one
consistent experience and stores can fulfil digital orders efficiently.

Capabilities:
- Customers can place, modify and cancel orders from the web storefront and the mobile app
- Store associates fulfil buy-online-pickup-in-store (BOPIS) orders and see near real-time inventory
- Payments go through our existing payment gateway; card data must never touch our systems unencrypted
- Order lifecycle events (placed, picked, ready, shipped) trigger customer notifications by SMS, email and push
- Integrate with the on-premises ERP for inventory reservations and financial postings
- Provide near real-time sales dashboards for merchandising teams

Non-functional expectations:
- 99.95% availability; the platform must survive the loss of an Azure region
- RTO 30 minutes, RPO 5 minutes
- Black Friday peak of about 25,000 orders per minute, roughly 10x normal load
- PCI DSS scope must be minimized and customer PII protected
- p95 API latency under 300 ms
- Target run-rate budget of $60k per month at normal load
