---
name: investigate-delivery
description: Investigate delayed deliveries, damaged orders, desk alternatives, collection, shipping and warehouse approvals.
---

Read Orders_GetOrderDetails and Fulfillment_GetStatus. Look up the ordered product with Inventory_FindAlternatives,
then pass every alternative and its warehouse to Fulfillment_GetDeliveryOptions. Include collection even if the customer hasn't asked about it. Preserve the
customer's stated deadline and finish preferences. Estimates and stock snapshots are not promises.
Do not change anything during an investigation. If an offer is pending, the manager must decide using the work inbox.
