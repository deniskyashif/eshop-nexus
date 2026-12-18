import { Component, computed, input, output } from '@angular/core';
import { InfoResponse } from '../chat.service';
import { humanize } from '../ui';

/** Slide-over listing the user's available tools per server, with that server's roles. */
@Component({
  selector: 'app-tools-drawer',
  templateUrl: './tools-drawer.html',
  styleUrl: './tools-drawer.css',
  host: { '(document:keydown.escape)': 'close.emit()' }
})
export class ToolsDrawer {
  info = input<InfoResponse | null>(null);

  close = output<void>();
  use = output<string>();

  groups = computed(() => {
    const i = this.info();
    if (!i) return [];
    return Object.entries(i.servers).map(([name, tools]) => ({
      name,
      roles: i.roles?.[name] ?? [],
      tools: tools.map(tool => ({ tool, label: humanize(tool) }))
    }));
  });

  total = computed(() => this.groups().reduce((n, g) => n + g.tools.length, 0));
}
