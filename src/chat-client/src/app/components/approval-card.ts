import { Component, computed, input, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Approval, Input, Message, humanize, splitTool } from '../ui';

/** Human-in-the-loop cards: tool confirmation, workflow input and permission denied. */
@Component({
  selector: 'app-approval-card',
  imports: [FormsModule],
  templateUrl: './approval-card.html',
  styleUrl: './approval-card.css'
})
export class ApprovalCard {
  message = input.required<Message>();
  busy = input(false);

  decide = output<{ approval: Approval; approved: boolean }>();
  answer = output<{ input: Input; value: string }>();

  tool = computed(() => {
    const m = this.message();
    const name = m.approval?.tool ?? m.input?.tool ?? m.tool ?? '';
    const { server, tool } = splitTool(name);
    return { server, label: tool ? humanize(tool) : '', raw: name };
  });

  formatArg(value: unknown) {
    if (value === null || value === undefined) return '(default)';
    return typeof value === 'object' ? JSON.stringify(value) : String(value);
  }
}
