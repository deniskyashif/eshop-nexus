import { Component, computed, input } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { humanize, parseSteps, stepServers } from '../ui';

/** Tool-call timeline built from progress lines. `live` renders expanded; otherwise a collapsible summary. */
@Component({
  selector: 'app-step-timeline',
  imports: [NgTemplateOutlet],
  templateUrl: './step-timeline.html',
  styleUrl: './step-timeline.css'
})
export class StepTimeline {
  lines = input<string[]>([]);
  live = input(false);

  steps = computed(() => parseSteps(this.lines()));
  servers = computed(() => stepServers(this.steps()));
  toolSteps = computed(() => this.steps().filter(s => s.status !== 'info').length);

  humanize = humanize;
}
