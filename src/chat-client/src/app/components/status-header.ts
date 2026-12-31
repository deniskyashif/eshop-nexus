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
  /** Splits a display name such as "Bob Support (Support Agent)" into the name and job title. */
  person = computed(() => {
    const display = this.userName() ?? '';
    const match = /^(.*?)\s*\(([^()]+)\)$/.exec(display);
    return { name: match?.[1] || display, title: match?.[2] };
  });
  permissionSummary = computed(() => {
    const count = this.roles().length;
    return count ? `${count} permission${count === 1 ? '' : 's'}` : 'No app roles';
  });
  initials = computed(() => initials(this.person().name));
}
