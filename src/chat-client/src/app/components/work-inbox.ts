import { Component, DestroyRef, inject, output, signal } from '@angular/core';
import { DatePipe, formatDate } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { HubConnectionBuilder } from '@microsoft/signalr';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { catchError, merge, of, Subject, switchMap, timer } from 'rxjs';

interface Offer {
  orderId: string;
  offerId: string;
  warehouseId: string;
  extraCost: number;
  requestedDeliveryBy?: string | null;
  expiresAt: string;
}

@Component({
  selector: 'app-work-inbox',
  imports: [DatePipe],
  template: `
    @if (notice()) { <p class="notice" role="status">{{ notice() }}</p> }
    @if (pending().length) {
      <h2>
        <button type="button" [attr.aria-expanded]="open()" (click)="open.set(!open())">
          Work inbox ({{ pending().length }}) {{ open() ? '▾' : '▸' }}
        </button>
      </h2>
    }
    @for (offer of open() ? pending() : []; track offer.offerId) {
      <section class="glass" aria-live="polite">
        <header>
          <svg viewBox="0 0 24 24" width="24" height="24" fill="none" stroke="currentColor" stroke-width="2"
            stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
            <path d="M6 16V10a6 6 0 0 1 12 0v6l2 2H4Z" /><path d="M10 21q2 2 4 0" />
            <path d="M3 5 1.5 3.5M21 5l1.5-1.5" />
          </svg>
          <strong>{{ offer.orderId }} · Shipping</strong>
        </header>
        <div class="detail">
          <span>{{ offer.warehouseId }} · €{{ offer.extraCost }} additional shipping</span>
          @if (offer.requestedDeliveryBy) {
            <span>Delivery needed by {{ offer.requestedDeliveryBy | date:'EEE, MMM d' }}</span>
          }
          <span class="expires">
            <svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2"
              stroke-linecap="round" aria-hidden="true"><circle cx="12" cy="12" r="9" /><path d="M12 7v5l3 2" /></svg>
            Hold expires at {{ offer.expiresAt | date:'shortTime' }}
          </span>
        </div>
        <div class="actions">
          <button class="btn btn-ghost" (click)="ask(offer)">Investigate</button>
          <button class="btn btn-primary" [disabled]="saving()" (click)="decide(offer, true)">Approve €{{ offer.extraCost }}</button>
          <button class="btn btn-ghost" [disabled]="saving()" (click)="decide(offer, false)">Decline</button>
        </div>
      </section>
    }
  `,
  styles: `
    :host {
      display: flex; flex-direction: column; gap: 16px; flex: none; max-height: 45%; overflow-y: auto;
      padding: 0 22px;
    }
    h2, .notice { flex: none; }
    h2 { margin: 0; padding-top: 12px; font-size: 1rem; }
    h2 button { padding: 0; font-weight: 700; }
    section { flex: none; padding-bottom: 16px; animation: rise .2s ease-out; }
    section:last-child { margin-bottom: 8px; }
    header {
      display: flex; align-items: center; gap: 12px; padding: 12px 18px 10px; font-size: 1.1rem;
      border-bottom: var(--stroke) solid var(--ink);
    }
    header svg { color: var(--warn); flex: none; }
    .detail {
      display: flex; flex-wrap: wrap; justify-content: space-between; gap: 8px; padding: 14px 22px; font-size: 1.05rem;
    }
    .expires { display: inline-flex; align-items: center; gap: 6px; font-size: .95rem; }
    .actions { display: flex; flex-wrap: wrap; gap: 12px; padding: 0 22px; }
    .notice { margin: 0; font-size: .85rem; color: var(--muted); }
  `
})
export class WorkInbox {
  private http = inject(HttpClient);
  private reload = new Subject<void>();
  pending = signal<Offer[]>([]);
  saving = signal(false);
  open = signal(true);
  notice = signal('');
  investigate = output<{ prompt: string; investigationOnly: true }>();

  constructor() {
    const hub = new HubConnectionBuilder().withUrl('/work-updates').withAutomaticReconnect().build();
    hub.on('WorkChanged', () => this.reload.next());
    hub.onreconnected(() => this.reload.next());
    void hub.start().catch(() => {}); // The durable inbox also refreshes after missed pushes.
    inject(DestroyRef).onDestroy(() => void hub.stop());
    merge(timer(0, 15000), this.reload).pipe(
      switchMap(() => this.http.get<Offer[]>('/api/work').pipe(catchError(() => of(null)))),
      takeUntilDestroyed()
    ).subscribe(items => {
      this.pending.set(items ?? []);
      if (!items) this.notice.set('Inbox unavailable. Retrying…');
      else if (this.notice().startsWith('Inbox unavailable')) this.notice.set('');
    });
  }

  ask(offer: Offer) {
    this.open.set(false); // Make room for the answer.
    const deadline = offer.requestedDeliveryBy
      ? ` by ${formatDate(offer.requestedDeliveryBy, 'EEE, MMM d', 'en-US')}`
      : '';
    this.investigate.emit({
      prompt: `For ${offer.orderId}, can we deliver${deadline} for less than €${offer.extraCost}?`,
      investigationOnly: true
    });
  }

  decide(offer: Offer, approved: boolean) {
    this.saving.set(true);
    const done = (message: string) => {
      this.saving.set(false);
      this.notice.set(`${offer.orderId}: ${message}`);
      this.reload.next();
    };
    this.http.post(`/api/work/${offer.offerId}/${approved ? 'approve' : 'decline'}`, {}).subscribe({
      next: () => done('Decision submitted. Check fulfillment for the outcome.'),
      error: () => done('Decision not confirmed. Refreshing pending offers.')
    });
  }
}
