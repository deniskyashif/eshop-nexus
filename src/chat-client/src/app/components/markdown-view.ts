import {
  Component, ElementRef, HostListener, SecurityContext, ViewEncapsulation, effect, inject, input, signal, viewChild
} from '@angular/core';
import { DomSanitizer } from '@angular/platform-browser';
import { Marked, Tokens } from 'marked';

type Mermaid = typeof import('mermaid').default;

/** Diagram keywords a model may emit in an unlabeled code fence. */
const DIAGRAM_START = /^\s*(flowchart|graph|sequenceDiagram|stateDiagram(-v2)?|classDiagram|erDiagram|journey|gantt|mindmap)\b/;

let mermaidLoad: Promise<Mermaid> | undefined;
let diagramId = 0;

/** Loads Mermaid on first use only (it is large), configured for untrusted (LLM) input and the light UI. */
function loadMermaid(): Promise<Mermaid> {
  return mermaidLoad ??= import('mermaid').then(({ default: mermaid }) => {
    mermaid.initialize({
      startOnLoad: false,
      securityLevel: 'strict',
      theme: 'neutral',
      fontFamily: 'inherit',
      flowchart: { htmlLabels: false }
    });
    return mermaid;
  });
}

/**
 * Renders assistant Markdown. Mermaid blocks (```mermaid, or unlabeled fences starting with a diagram keyword) become
 * SVG diagrams with a toolbar (diagram/source toggle, copy, enlarge); click a diagram to enlarge it. Invalid diagrams
 * fall back to their source with a note. The HTML is sanitized before insertion, as with [innerHTML].
 */
@Component({
  selector: 'app-markdown-view',
  template: `
    <div #host></div>
    @if (zoomed()) {
      <div class="mdv-zoom" (click)="zoomed.set(false)" role="dialog" aria-label="Enlarged diagram">
        <button type="button" class="mdv-zoom-close" aria-label="Close">✕</button>
        <div #zoom class="mdv-zoom-body" (click)="$event.stopPropagation()"></div>
      </div>
    }
  `,
  styleUrl: './markdown-view.css',
  encapsulation: ViewEncapsulation.None
})
export class MarkdownView {
  text = input.required<string>();

  private sanitizer = inject(DomSanitizer);
  private host = viewChild.required<ElementRef<HTMLElement>>('host');
  private zoomBody = viewChild<ElementRef<HTMLElement>>('zoom');
  zoomed = signal(false);
  private zoomSvg?: SVGElement;
  private generation = 0;

  constructor() {
    effect(() => void this.render(this.text()));
    effect(() => {
      const body = this.zoomBody()?.nativeElement;
      if (body && this.zoomSvg) body.replaceChildren(this.zoomSvg.cloneNode(true));
    });
  }

  @HostListener('document:keydown.escape')
  closeZoom() { this.zoomed.set(false); }

  private async render(text: string) {
    const generation = ++this.generation;
    const sources: string[] = [];
    const parser = new Marked({
      gfm: true,
      breaks: true,
      renderer: {
        code(token: Tokens.Code) {
          const lang = (token.lang ?? '').trim().toLowerCase();
          if (lang !== 'mermaid' && !(lang === '' && DIAGRAM_START.test(token.text))) return false;
          sources.push(token.text);
          return '<div class="mdv-diagram"></div>';
        }
      }
    });
    const html = parser.parse(text, { async: false }) as string;
    const host = this.host().nativeElement;
    host.innerHTML = this.sanitizer.sanitize(SecurityContext.HTML, html) ?? '';

    const slots = Array.from(host.querySelectorAll<HTMLElement>('.mdv-diagram'));
    if (slots.length === 0) return;
    slots.forEach((slot, i) => this.buildSlot(slot, sources[i] ?? ''));

    const mermaid = await loadMermaid();
    for (const [i, slot] of slots.entries()) {
      if (generation !== this.generation) return;
      await this.draw(mermaid, slot, sources[i] ?? '');
    }
  }

  /** Toolbar plus a diagram pane and a source pane; the diagram pane shows a placeholder until drawn. */
  private buildSlot(slot: HTMLElement, source: string) {
    const bar = el('div', 'mdv-bar');
    const label = el('span', 'mdv-label', 'Diagram');
    const toggle = button('Source', 'Show the Mermaid source');
    const copy = button('Copy', 'Copy the Mermaid source');
    const enlarge = button('⤢ Enlarge', 'Enlarge the diagram');
    bar.append(label, toggle, copy, enlarge);

    const view = el('div', 'mdv-view', 'Rendering diagram…');
    view.title = 'Click to enlarge';
    const pre = el('pre', 'mdv-source');
    pre.append(el('code', '', source));
    pre.hidden = true;
    slot.append(bar, view, pre);

    toggle.onclick = () => {
      const showSource = pre.hidden === true;
      pre.hidden = !showSource;
      view.hidden = showSource;
      toggle.textContent = showSource ? 'Diagram' : 'Source';
      enlarge.disabled = showSource || !view.querySelector('svg');
    };
    copy.onclick = async () => {
      await navigator.clipboard?.writeText(source);
      copy.textContent = 'Copied';
      setTimeout(() => (copy.textContent = 'Copy'), 1200);
    };
    const open = () => {
      const svg = view.querySelector('svg');
      if (!svg) return;
      this.zoomSvg = svg;
      this.zoomed.set(true);
    };
    enlarge.onclick = open;
    enlarge.disabled = true;
    view.onclick = open;
  }

  private async draw(mermaid: Mermaid, slot: HTMLElement, source: string) {
    const view = slot.querySelector<HTMLElement>('.mdv-view')!;
    const id = `mdv-diagram-${++diagramId}`;
    try {
      const { svg } = await mermaid.render(id, source);
      view.innerHTML = svg;
      slot.querySelector<HTMLButtonElement>('.mdv-bar button:last-child')!.disabled = false;
    } catch (error) {
      // Mermaid leaves its error graphic in the document body; remove it and show the source instead.
      document.getElementById(id)?.remove();
      document.getElementById('d' + id)?.remove();
      view.hidden = true;
      view.onclick = null;
      slot.querySelector<HTMLElement>('.mdv-source')!.hidden = false;
      const bar = slot.querySelector<HTMLElement>('.mdv-bar')!;
      bar.querySelectorAll('button:not(:nth-of-type(2))').forEach(b => b.remove());
      bar.querySelector('.mdv-label')!.textContent = 'Diagram could not be rendered; showing source';
      bar.classList.add('mdv-error');
      console.warn('Mermaid render failed', error);
    }
  }
}

function el<K extends keyof HTMLElementTagNameMap>(tag: K, className: string, text?: string) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

function button(text: string, title: string) {
  const b = el('button', '', text);
  b.type = 'button';
  b.title = title;
  return b;
}
