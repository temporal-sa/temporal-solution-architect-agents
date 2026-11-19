# Prescription Refill & Pickup Notification Service

A regional pharmacy chain wants patients to request prescription refills online and be notified when their
order is ready for pickup. Today refills are phoned in and pharmacists re-key them into the pharmacy
management system, which causes delays and errors.

Capabilities:
- Patients sign in and request refills from the web portal and the mobile app
- Pharmacists review and approve refill requests in a work queue integrated with the on-premises pharmacy management system
- Insurance eligibility is verified through a third-party clearinghouse API before fulfilment
- Refill status changes trigger SMS and email notifications to the patient
- Patients can view their refill history and upcoming refills
- Pharmacy managers get operational reporting on refill turnaround times

Non-functional expectations:
- The system handles PHI, so HIPAA compliance is mandatory, with an audit trail of every PHI access
- 99.9% availability during store hours (7am to 10pm local time)
- RPO 15 minutes, RTO 4 hours
- About 1.2 million patients, with a peak of 3,000 concurrent users on Monday mornings
- All data must stay in US regions, with private connectivity back to on-premises systems
- A single refill can take up to 72 hours while waiting on a pharmacist or the insurer
