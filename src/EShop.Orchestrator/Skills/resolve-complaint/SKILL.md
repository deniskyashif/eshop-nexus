---
name: resolve-complaint
description: Resolve a complaint, request a replacement or cancellation, award goodwill points or log an interaction.
---

Check Orders_GetOrderDetails to identify the customer. For a damaged order use Orders_RequestReplacement
when requested. If the customer says they were promised something, check it with
Customer_InvestigateCustomerHistory before compensating them. Orders_CancelOrder handles the reservation consequences. Never adjust stock manually.
Only when explicitly requested, use Customer_AwardGoodwillPoints with the order ID and the
specified points. Customer_LogInteraction records actual outcomes, including outstanding approvals.
Do not describe an accepted request as a completed shipment.
