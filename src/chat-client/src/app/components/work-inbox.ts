import { Component, DestroyRef, inject, output, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { HubConnectionBuilder } from '@microsoft/signalr';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { catchError, merge, of, Subject, switchMap, timer } from 'rxjs';

interface Offer {
  orderId: string;
  offerId: string;
  warehouseId: string;
  extraCost: number;
  expiresAt: string;
}

@Component({
  selector: 'app-work-inbox',
  imports: [DatePipe],
  template: `
    @if (notice()) { <p role="status">{{ notice() }}</p> }
    @for (offer of pending(); track offer.offerId) {
      <section aria-live="polite">
        <strong>{{ offer.orderId }} · Warehouse approval</strong>
        <p>{{ offer.warehouseId }} · €{{ offer.extraCost }} additional shipping ·
          Expires {{ offer.expiresAt | date:'shortTime' }}</p>
        <button class="btn" (click)="ask(offer)">Investigate</button>
        <button class="btn btn-primary" [disabled]="saving()" (click)="decide(offer, true)">Approve €{{ offer.extraCost }}</button>
        <button class="btn" [disabled]="saving()" (click)="decide(offer, false)">Decline</button>
      </section>
    }
  `,
  styles: `section { border: 1px solid currentColor; padding: 1rem; border-radius: 1rem; margin: .6rem 0; }
    button { margin-right: .5rem; }`
})
export class WorkInbox {
  private http = inject(HttpClient);
  private reload = new Subject<void>();
  pending = signal<Offer[]>([]);
  saving = signal(false);
  notice = signal('');
  investigate = output<string>();

  constructor() {
    const hub = new HubConnectionBuilder().withUrl('/work-updates').withAutomaticReconnect().build();
    hub.on('changed', () => this.reload.next());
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
    this.investigate.emit(`For ${offer.orderId}, can we deliver before Monday for less than €${offer.extraCost}?`);
  }

  decide(offer: Offer, approved: boolean) {
    this.saving.set(true);
    const done = (message: string) => {
      this.saving.set(false);
      this.notice.set(`${offer.orderId}: ${message}`);
      this.reload.next();
    };
    this.http.post(`/api/work/${offer.offerId}/${approved}`, {}).subscribe({
      next: () => done('Decision submitted. Check fulfillment for the outcome.'),
      error: () => done('Decision not confirmed. Refreshing pending offers.')
    });
  }
}
