import { Component, computed, input, output, signal } from '@angular/core';
import { InfoResponse } from '../chat.service';
import { initials } from '../ui';

/** App header: live orchestrator status, model, tool count, user and actions. */
@Component({
  selector: 'app-status-header',
  templateUrl: './status-header.html',
  styleUrl: './status-header.css',
  host: { '(document:keydown.escape)': 'menuOpen.set(false)' }
})
export class StatusHeader {
  info = input<InfoResponse | null>(null);
  online = input(true);
  userName = input<string | null>(null);
  roles = input<string[]>([]);
  busy = input(false);
  signedIn = input(false);

  toggleTools = output<void>();
  newChat = output<void>();
  signOut = output<void>();

  menuOpen = signal(false);

  toolCount = computed(() =>
    Object.values(this.info()?.servers ?? {}).reduce((count, tools) => count + tools.length, 0));
  initials = computed(() => initials(this.userName() ?? ''));
}
