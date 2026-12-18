import { Component, computed, input, output } from '@angular/core';
import { LEARN_STARTERS, Starter, STARTERS, hasTool } from '../ui';

/** Empty-state welcome with prompt chips limited to tools the user can use. */
@Component({
  selector: 'app-starter-chips',
  templateUrl: './starter-chips.html',
  styleUrl: './starter-chips.css'
})
export class StarterChips {
  servers = input<Record<string, string[]> | undefined>(undefined);
  userName = input<string | null>(null);

  pick = output<Starter>();

  starters = computed(() => STARTERS.filter(s => hasTool(this.servers(), s.tool)));
  learn = computed(() => LEARN_STARTERS.filter(s => hasTool(this.servers(), s.tool)));
}
