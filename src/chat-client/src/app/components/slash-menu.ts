import { Component, input, output } from '@angular/core';
import { Command } from '../ui';

/** Popup listing slash commands; selection and keyboard handling live in the parent. */
@Component({
  selector: 'app-slash-menu',
  templateUrl: './slash-menu.html',
  styleUrl: './slash-menu.css'
})
export class SlashMenu {
  commands = input<Command[]>([]);
  active = input(0);

  pick = output<Command>();
  hover = output<number>();
}
