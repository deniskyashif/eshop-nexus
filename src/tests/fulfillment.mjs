// Run once against a freshly started AppHost with Demo__Auth=None: ORD-8472 can only be replaced once. No model required.
import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';

async function request(port, path, data, expected = 200) {
  const response = await fetch(`http://localhost:${port}${path}`, data === undefined ? {} : {
    method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(data)
  });
  const body = await response.text();
  assert.equal(response.status, expected, `${path}: ${body}`);
  return JSON.parse(body);
}

async function eventually(read, matches) {
  const deadline = Date.now() + 30000;
  let value;
  do {
    value = await read();
    if (matches(value)) return value;
    await delay(300);
  } while (Date.now() < deadline);
  assert.fail(`Timed out waiting for ${matches}; last result ${JSON.stringify(value)}`);
}

const stock = () => request(5101, '/stock/DESK-OAK-140/AMS-01');
const initial = (await stock()).quantity;
assert.ok(initial > 0, 'Need at least one available oak desk');
const details = { customerId: 'CUST-901', sku: 'DESK-OAK-140', warehouseId: 'UTR-01', quantity: 1 };
if (process.argv.includes('--missed-date')) {
  // No route arrives today, so nothing is held or offered. Needs a fresh AppHost, like the default run.
  const today = new Date().toISOString().slice(0, 10);
  await request(5102, '/orders/ORD-8472/replacement', { product: 'DESK-OAK-140', requestedDeliveryBy: today });
  await eventually(() => request(5104, '/status/ORD-8472'), p => p.stage === 'NeedsAttention');
  assert.equal((await stock()).quantity, initial);
  console.log('A delivery date no route can meet was referred to support without holding stock');
  process.exit(0);
}
if (process.argv.includes('--expiry')) {
  const order = await request(5102, '/orders', details, 202);
  const progress = () => request(5104, `/status/${order.orderId}`);
  const offer = await eventually(progress, p => p.stage === 'AwaitingApproval');
  await eventually(progress, p => p.stage === 'NeedsAttention');
  await request(5100, `/api/work/${offer.offerId}/approve`, {}, 409);
  assert.equal((await stock()).quantity, initial);
  console.log('Expired offer rejected and stock restored');
  process.exit(0);
}
for (const approve of [true, false]) {
  const order = await request(5102, '/orders', details, 202);
  assert.equal(order.status, 'Accepted');
  const path = `/orders/${order.orderId}`;
  const progress = () => request(5104, `/status/${order.orderId}`);
  const offer = await eventually(progress, p => p.stage === 'AwaitingApproval');
  assert.equal(offer.extraCost, 45);
  assert.equal((await stock()).quantity, initial - 1);
  const inbox = await request(5100, '/api/work');
  assert.ok(inbox.some(item => item.offerId === offer.offerId));
  const decision = `/api/work/${offer.offerId}/${approve ? 'approve' : 'decline'}`;
  await request(5100, decision, {});
  await request(5100, decision, {}, 409);
  if (approve) {
    await eventually(() => request(5102, path), o => o.status === 'ReadyForDispatch');
    assert.equal((await stock()).quantity, initial - 1);
  } else {
    await eventually(progress, p => p.stage === 'NeedsAttention');
    assert.equal((await stock()).quantity, initial);
  }
  await request(5102, `${path}/cancel`, {});
  await eventually(stock, s => s.quantity === initial);
  await eventually(progress, p => p.stage === 'Cancelled');
  console.log(`${order.orderId}: ${approve ? 'approval' : 'decline'}, stale decision, compensation and cancellation OK`);
}

const profile = '/customers/CUST-901';
const before = (await request(5103, profile)).loyaltyPoints;
const awardOrder = `ORD-${crypto.randomUUID().replaceAll('-', '')}`;
const award = `${profile}/loyalty?orderId=${awardOrder}`;
for (let i = 0; i < 2; i++) {
  const result = await request(5103, award, { points: 10 });
  assert.equal(result.loyaltyPoints, before + 10);
}
await request(5103, award, { points: 11 }, 409);
await request(5103, award.toLowerCase().replace(profile.toLowerCase(), profile), { points: 11 }, 409);
await request(5103, `${profile}/loyalty?orderId=goodwill-2`, { points: 10 }, 400);
console.log('Goodwill idempotency OK');

const sunday = new Date();
sunday.setUTCDate(sunday.getUTCDate() + 7 - sunday.getUTCDay());
const requestedBy = sunday.toISOString().slice(0, 10);
const replacement = await request(5102, '/orders/ORD-8472/replacement', {
  product: 'DESK-OAK-140',
  requestedDeliveryBy: requestedBy
});
assert.equal(replacement.requestedDeliveryBy, requestedBy);
const replacementProgress = await eventually(
  () => request(5104, '/status/ORD-8472'),
  progress => progress.requestedDeliveryBy === requestedBy
);
assert.equal(replacementProgress.requestedDeliveryBy, requestedBy);
assert.equal(replacementProgress.replacementReason, 'Damaged');
await request(5102, '/orders/ORD-8472/cancel', {});
await eventually(() => request(5104, '/status/ORD-8472'), p => p.stage === 'Cancelled');
await eventually(stock, s => s.quantity === initial);
console.log('Replacement product, reason and requested date reached Fulfillment');
