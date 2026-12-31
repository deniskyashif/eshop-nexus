import { Component, ElementRef, OnInit, computed, inject, signal, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { NgTemplateOutlet } from '@angular/common';
import { ApprovalDecision, ChatError, InputAnswer, ChatService, InfoResponse, StreamEvent } from './chat.service';
import { AuthService } from './auth.service';
import { Approval, Command, COMMANDS, Feedback, Input, Message, Starter, hasTool, humanize, initials } from './ui';
import { StatusHeader } from './components/status-header';
import { StarterChips } from './components/starter-chips';
import { StepTimeline } from './components/step-timeline';
import { ApprovalCard } from './components/approval-card';
import { ToolsDrawer } from './components/tools-drawer';
import { SlashMenu } from './components/slash-menu';
import { MarkdownView } from './components/markdown-view';
import { WorkInbox } from './components/work-inbox';

@Component({
  selector: 'app-root',
  imports: [FormsModule, NgTemplateOutlet, StatusHeader, StarterChips, StepTimeline, ApprovalCard, ToolsDrawer, SlashMenu, MarkdownView, WorkInbox],
  templateUrl: './app.html',
  styleUrl: './app.css'
})
export class App implements OnInit {
  private chat = inject(ChatService);
  auth = inject(AuthService);
  private scroller = viewChild<ElementRef<HTMLElement>>('scroller');
  private composer = viewChild<ElementRef<HTMLTextAreaElement>>('composer');

  messages = signal<Message[]>([]);
  info = signal<InfoResponse | null>(null);
  online = signal(true);
  busy = signal(false);
  progress = signal<string[]>([]);
  investigationOnly = signal(false);
  showTools = signal(false);
  hasInbox = computed(() => hasTool(this.info()?.servers, 'ListPendingApprovals'));
  sessionId?: string;
  draft = '';

  /** Slash-command menu state; derived from the draft on every change. */
  slashQuery = signal<string | null>(null);
  slashIndex = signal(0);
  slashCommands = computed(() => {
    const q = this.slashQuery();
    if (q === null) return [];
    return COMMANDS.filter(c => c.name.startsWith(q) && hasTool(this.info()?.servers, c.tool));
  });

  initials = initials;

  async ngOnInit() {
    try { await this.auth.init(); } catch { this.online.set(false); }
    this.refreshInfo();
    setInterval(() => this.refreshInfo(), 10000);
  }

  private refreshInfo() {
    if (!this.auth.ready) return;
    this.chat.info().subscribe({
      next: i => { this.info.set(i); this.online.set(true); },
      error: (e: { status?: number }) => {
        if (e.status === 401) { this.auth.expired(); return; }
        this.online.set(false);
      }
    });
  }

  signInError = signal<string | null>(null);

  async signIn(devUser?: string) {
    this.signInError.set(null);
    try {
      await this.auth.signIn(devUser);
      this.messages.set([]);
      this.sessionId = undefined;
      this.investigationOnly.set(false);
      this.refreshInfo();
    } catch (e) {
      this.signInError.set(e instanceof Error ? e.message : 'Sign-in failed');
    }
  }

  async signOut() {
    this.newChat();
    this.info.set(null);
    await this.auth.signOut();
  }

  /** Roles for the header popover: from the sign-in response, else from /api/info. */
  userRoles = computed(() => {
    const own = this.auth.user()?.roles;
    if (own?.length) return own;
    return [...new Set(Object.values(this.info()?.roles ?? {}).flat())];
  });

  pickStarter(s: Starter) {
    if (s.send) {
      this.draft = s.prompt;
      this.send();
    } else {
      this.fillDraft(s.prompt);
    }
  }

  /** From the tools drawer: draft a request that names the tool. */
  useTool(tool: string) {
    this.showTools.set(false);
    this.fillDraft(`Use ${tool} to `);
  }

  onDraftChange(value: string) {
    const match = /^\/(\w*)$/.exec(value);
    this.slashQuery.set(match ? match[1].toLowerCase() : null);
    this.slashIndex.set(0);
  }

  runCommand(c: Command) {
    this.slashQuery.set(null);
    if (c.action === 'tools') {
      this.draft = '';
      this.showTools.set(true);
    } else if (c.action === 'new') {
      this.draft = '';
      if (!this.busy()) this.newChat();
    } else {
      this.fillDraft(c.prompt ?? '');
    }
  }

  private fillDraft(text: string) {
    this.draft = text;
    this.slashQuery.set(null);
    setTimeout(() => {
      const el = this.composer()?.nativeElement;
      if (!el) return;
      el.focus();
      el.setSelectionRange(text.length, text.length);
    });
  }

  startInvestigation(prompt: string) {
    this.newChat();
    this.investigationOnly.set(true);
    this.push({ role: 'user', text: prompt });
    this.run(prompt, undefined, undefined, true);
  }

  endInvestigation() {
    this.investigationOnly.set(false);
  }

  humanize = humanize;

  send() {
    const prompt = this.draft.trim();
    if (!prompt || this.busy()) return;
    this.draft = '';
    this.slashQuery.set(null);
    this.push({ role: 'user', text: prompt });
    this.markApprovalsDecided(); // a new prompt declines any pending approval server-side
    this.run(prompt);
  }

  /** Confirm or cancel a proposed tool call (e.g. RequestReplacement). Nothing changes until confirmed. */
  decide(approval: Approval, approved: boolean) {
    if (this.busy() || approval.decided) return;
    this.push({ role: 'user', text: approved ? `Confirmed ${approval.tool}` : `Cancelled ${approval.tool}` });
    this.markApprovalsDecided();
    this.run(null, { requestId: approval.requestId, approved });
  }

  /** Answer a question from a paused workflow (e.g. which product). The updated call then needs a new approval. */
  answer(input: Input, value: string) {
    value = value.trim();
    if (this.busy() || input.decided || !value) return;
    this.push({ role: 'user', text: `${input.field}: ${value}` });
    this.markApprovalsDecided();
    this.run(null, undefined, { requestId: input.requestId, value });
  }

  /** Mock feedback: kept in memory only, not sent to the backend. */
  rate(m: Message, rating: 'up' | 'down') {
    this.updateFeedback(m, { rating, comment: '', editing: rating === 'down', sent: rating === 'up' });
  }

  submitFeedback(m: Message, skip = false) {
    if (!m.feedback) return;
    const comment = skip ? '' : m.feedback.comment.trim();
    this.updateFeedback(m, { ...m.feedback, comment, editing: false, sent: true });
  }

  private updateFeedback(m: Message, feedback: Feedback) {
    if (feedback.sent) console.info('feedback (mock)', { rating: feedback.rating, comment: feedback.comment, reply: m.text });
    this.messages.update(a => a.map(x => x === m ? { ...x, feedback } : x));
  }

  private markApprovalsDecided() {
    this.messages.update(a => a.map(m =>
      m.approval && !m.approval.decided ? { ...m, approval: { ...m.approval, decided: true } } :
      m.input && !m.input.decided ? { ...m, input: { ...m.input, decided: true } } : m));
  }

  private run(
    prompt: string | null,
    approval?: ApprovalDecision,
    input?: InputAnswer,
    investigationOnly = this.investigationOnly()
  ) {
    this.busy.set(true);
    this.progress.set([]);
    const steps: string[] = [];
    const approvals: Approval[] = [];
    const inputs: Input[] = [];
    let finished = false;
    const onEvent = (e: StreamEvent) => {
      if (e.type === 'session') this.sessionId = e.sessionId;
      else if (e.type === 'progress') { steps.push(e.message); this.progress.set([...steps]); this.scrollDown(); }
      else if (e.type === 'forbidden') this.push({ role: 'forbidden', text: e.message, tool: e.tool });
      else if (e.type === 'approval') {
        approvals.push({ requestId: e.requestId, tool: e.tool, arguments: Object.entries(e.arguments ?? {}) });
      }
      else if (e.type === 'input') {
        inputs.push({ requestId: e.requestId, tool: e.tool, field: e.field, question: e.question, options: e.options, error: e.error, value: '' });
      }
      else if (e.type === 'reply') {
        finished = true;
        this.sessionId = e.sessionId;
        if (e.reply.trim() || (!approvals.length && !inputs.length)) this.push({ role: 'assistant', text: e.reply, steps });
        for (const i of inputs) this.push({ role: 'input', text: '', input: i });
        for (const a of approvals) this.push({ role: 'approval', text: '', approval: a });
      } else if (e.type === 'error') {
        finished = true;
        this.push({ role: 'error', text: e.error });
      }
    };
    this.chat.stream(prompt, this.sessionId, onEvent, approval, input, investigationOnly)
      .then(() => { if (!finished) this.push({ role: 'error', text: 'Connection closed before a reply was received.' }); })
      .catch((e: unknown) => {
        if (e instanceof ChatError && e.status === 404) this.sessionId = undefined; // session expired
        this.push({ role: 'error', text: e instanceof Error ? e.message : 'Request failed' });
      })
      .finally(() => { this.busy.set(false); this.progress.set([]); });
  }

  newChat() {
    if (this.sessionId) this.chat.deleteSession(this.sessionId).subscribe({ error: () => {} });
    this.sessionId = undefined;
    this.messages.set([]);
    this.investigationOnly.set(false);
  }

  onKey(e: Event) {
    const k = e as KeyboardEvent;
    const commands = this.slashCommands();
    if (this.slashQuery() !== null) {
      const count = commands.length;
      if (k.key === 'Escape') { k.preventDefault(); this.slashQuery.set(null); return; }
      if (count && k.key === 'ArrowDown') { k.preventDefault(); this.slashIndex.update(i => (i + 1) % count); return; }
      if (count && k.key === 'ArrowUp') { k.preventDefault(); this.slashIndex.update(i => (i - 1 + count) % count); return; }
      if (count && (k.key === 'Enter' || k.key === 'Tab') && !k.shiftKey) {
        k.preventDefault();
        this.runCommand(commands[this.slashIndex()] ?? commands[0]);
        return;
      }
    }
    if (k.key === 'Enter' && !k.shiftKey) { k.preventDefault(); this.send(); }
  }

  private push(m: Message) {
    this.messages.update(a => [...a, m]);
    this.scrollDown();
  }

  private scrollDown() {
    setTimeout(() => {
      const el = this.scroller()?.nativeElement;
      if (el) el.scrollTop = el.scrollHeight;
    });
  }
}
