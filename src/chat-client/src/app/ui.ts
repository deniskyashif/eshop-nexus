/** UI-only helpers: message models, progress parsing, labels, starter prompts and slash commands. */

export interface Approval { requestId: string; tool: string; arguments: [string, unknown][]; decided?: boolean; }

export interface Input {
  requestId: string;
  tool: string;
  field: string;
  question: string;
  options: string[];
  error?: string | null;
  value: string;
  decided?: boolean;
}

export interface Feedback { rating: 'up' | 'down'; comment: string; editing?: boolean; sent?: boolean; }

export interface Message {
  role: 'user' | 'assistant' | 'error' | 'approval' | 'input' | 'forbidden';
  text: string;
  tool?: string;
  steps?: string[];
  approval?: Approval;
  input?: Input;
  feedback?: Feedback;
}

export type StepStatus = 'running' | 'ok' | 'failed' | 'paused' | 'info';

export interface Step {
  server: string | null;
  tool: string;
  status: StepStatus;
  args: string;
  children: string[];
}

/** "Orders_GetOrderDetails" → { server: "Orders", tool: "GetOrderDetails" }. */
export function splitTool(name: string): { server: string | null; tool: string } {
  const i = name.indexOf('_');
  return i > 0 ? { server: name.slice(0, i), tool: name.slice(i + 1) } : { server: null, tool: name };
}

/** "GetStockLevel" → "Get stock level". */
export function humanize(name: string): string {
  const words = name.replace(/([a-z0-9])([A-Z])/g, '$1 $2').toLowerCase();
  return words.charAt(0).toUpperCase() + words.slice(1);
}

/**
 * Turns the orchestrator's progress lines ("→ Calling X(args)", "✓ X completed", "  workflow step", …)
 * into a timeline. Unrecognized lines become plain info steps.
 */
export function parseSteps(lines: readonly string[]): Step[] {
  const steps: Step[] = [];
  const open = new Map<string, Step>();
  for (const line of lines) {
    const call = /^→ Calling (\S+)\s*(.*)$/s.exec(line);
    if (call) {
      const step: Step = { ...splitTool(call[1]), status: 'running', args: (call[2] ?? '').trim(), children: [] };
      steps.push(step);
      open.set(call[1], step);
      continue;
    }
    const done = /^([✓✗⏸])\s+(\S+)\s+(.*)$/.exec(line);
    if (done) {
      const status: StepStatus = done[1] === '✓' ? 'ok' : done[1] === '✗' ? 'failed' : 'paused';
      const step = open.get(done[2]);
      if (step) {
        step.status = status;
        open.delete(done[2]);
      } else {
        steps.push({ ...splitTool(done[2]), status, args: '', children: [] });
      }
      continue;
    }
    if (/^\s+\S/.test(line)) {
      const parent = [...steps].reverse().find(s => s.server !== null || s.status !== 'info');
      if (parent) { parent.children.push(line.trim()); continue; }
    }
    steps.push({ server: null, tool: line.trim(), status: 'info', args: '', children: [] });
  }
  return steps;
}

/** Distinct server names touched by a set of steps. */
export function stepServers(steps: readonly Step[]): string[] {
  return [...new Set(steps.map(s => s.server).filter((s): s is string => !!s))];
}

/** A canned prompt. `tool` gates visibility; `send` false means fill the input so the user can complete it. */
export interface Starter { icon: string; label: string; prompt: string; tool: string; send: boolean; }

export const STARTERS: Starter[] = [
  { icon: '🔎', label: 'Investigate damaged desk', tool: 'FindAlternatives', send: true,
    prompt: 'Investigate ORD-8472. Emma\'s desk was damaged and she needs one before Monday. Compare delivery and collection options.' },
  { icon: '🚚', label: 'Request replacement', tool: 'RequestReplacement', send: true,
    prompt: 'Request a replacement for ORD-8472 and award Emma 100 goodwill points for the inconvenience.' },
  { icon: '📋', label: 'Show pending orders', prompt: 'Show me all pending orders.', tool: 'ListOrders', send: true },
  { icon: '📦', label: 'List inventory', prompt: 'List current inventory across warehouses.', tool: 'ListInventory', send: true },
  { icon: '🔎', label: 'Check stock for a SKU', prompt: 'Check the stock level for SKU ', tool: 'GetStockLevel', send: false },
  { icon: '🛒', label: 'Place an order', prompt: 'Place an order for customer ', tool: 'PlaceOrder', send: false },
  { icon: '⭐', label: 'Customer loyalty profile', prompt: 'Show the loyalty profile for customer ', tool: 'GetCustomerProfile', send: false },
  { icon: '👥', label: 'List customers', prompt: 'List all customers.', tool: 'ListCustomers', send: true }
];

/** Learning-mode prompts, answered by the orchestrator's read-only Guide_ tools (no role needed). */
export const LEARN_STARTERS: Starter[] = [
  { icon: '🧭', label: 'How does this PoC work?', prompt: 'Explain how this PoC works: give me a guided tour of the architecture.', tool: 'DescribeSystem', send: true },
  { icon: '🔌', label: 'Which MCP servers and tools?', prompt: 'Which MCP servers are connected and what tools does each expose?', tool: 'DescribeSystem', send: true },
  { icon: '🔐', label: 'What can I do, and why?', prompt: 'Explain my access: which tools can I use and which roles am I missing?', tool: 'ExplainMyAccess', send: true },
  { icon: '🔁', label: 'How does a chat turn flow?', prompt: 'Explain how a chat request flows from the UI through the agent to the MCP servers.', tool: 'ReadTopic', send: true },
  { icon: '🛒', label: 'How does fulfillment work?', prompt: 'Explain how the durable fulfillment saga works, including the hold and the approval.', tool: 'ReadTopic', send: true },
  { icon: '🗺️', label: 'Where is it in the code?', prompt: 'Where in the code is ', tool: 'FindCode', send: false }
];

export type CommandAction = 'fill' | 'tools' | 'new';

export interface Command { name: string; hint: string; action: CommandAction; prompt?: string; tool?: string; }

export const COMMANDS: Command[] = [
  { name: 'orders', hint: 'List orders', action: 'fill', prompt: 'Show me all orders.', tool: 'ListOrders' },
  { name: 'stock', hint: 'Check stock for a SKU', action: 'fill', prompt: 'Check the stock level for SKU ', tool: 'GetStockLevel' },
  { name: 'customer', hint: 'Look up a customer profile', action: 'fill', prompt: 'Show the profile for customer ', tool: 'GetCustomerProfile' },
  { name: 'explain', hint: 'Learn how this PoC works (architecture, MCP, auth, code)', action: 'fill', prompt: 'Explain how this PoC works: ', tool: 'DescribeSystem' },
  { name: 'tools', hint: 'Open the tools drawer', action: 'tools' },
  { name: 'new', hint: 'Start a new chat', action: 'new' }
];

/** True when the signed-in user's tool list (from /api/info) includes `tool` on any server. */
export function hasTool(servers: Record<string, string[]> | undefined, tool: string | undefined): boolean {
  if (!tool) return true;
  return Object.values(servers ?? {}).some(list => list.includes(tool));
}

export function initials(name: string): string {
  return name.split(/[\s@._-]+/).filter(Boolean).slice(0, 2).map(p => p[0]!.toUpperCase()).join('') || '?';
}
