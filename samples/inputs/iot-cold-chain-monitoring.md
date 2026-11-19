# Cold-Chain IoT Telemetry Monitoring

A food distribution company needs to monitor refrigerated trucks and warehouses to protect product
quality and prove compliance with food-safety regulations.

Capabilities:
- 50,000 sensors send temperature and humidity telemetry every 30 seconds
- Detect temperature excursions within 60 seconds and alert drivers and dispatchers
- Provision devices securely and push over-the-air configuration changes
- Retain historical telemetry for 2 years for food-safety audits
- Dashboards for operations teams and compliance reporting

Non-functional expectations:
- 99.9% availability, and alerting must keep working during a regional outage
- Connectivity is bursty: devices buffer readings offline and replay them when reconnected
- Telemetry must be partitioned by fleet and region
- Cost-efficient storage for cold historical data
