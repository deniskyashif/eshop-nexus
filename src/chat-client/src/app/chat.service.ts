import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpInterceptorFn } from '@angular/common/http';
import { Observable, from, switchMap } from 'rxjs';
import { AuthService } from './auth.service';

export interface ChatResponse { sessionId: string; reply: string; }
export type StreamEvent =
  | { type: 'session'; sessionId: string }
  | { type: 'progress'; message: string }
  | { type: 'approval'; requestId: string; tool: string; arguments: Record<string, unknown> | null }
  | { type: 'input'; requestId: string; tool: string; field: string; question: string; options: string[]; error?: string | null }
  | { type: 'forbidden'; tool: string; message: string }
  | { type: 'reply'; sessionId: string; reply: string }
  | { type: 'error'; error: string };

export class ChatError extends Error {
  constructor(message: string, public status?: number) { super(message); }
}

export interface ApprovalDecision { requestId: string; approved: boolean; }
export interface InputAnswer { requestId: string; value: string; }

export interface InfoResponse {
  backend: string;
  auth?: string;
  user?: string | null;
  /** App roles per system for the signed-in user (null when auth is off). */
  roles?: Record<string, string[]> | null;
  /** Tools per system that the signed-in user may use. */
  servers: Record<string, string[]>;
}

/** Adds the bearer token to orchestrator API calls. */
export const authInterceptor: HttpInterceptorFn = (req, next) => {
  const auth = inject(AuthService);
  return from(auth.token()).pipe(switchMap(token =>
    next(token ? req.clone({ setHeaders: { Authorization: `Bearer ${token}` } }) : req)));
};

@Injectable({ providedIn: 'root' })
export class ChatService {
  private http = inject(HttpClient);
  private auth = inject(AuthService);
  // Relative by default (dev proxy). Override by editing for direct access.
  private base = '/api';

  info(): Observable<InfoResponse> { return this.http.get<InfoResponse>(`${this.base}/info`); }
  send(prompt: string, sessionId?: string): Observable<ChatResponse> {
    return this.http.post<ChatResponse>(`${this.base}/chat`, { prompt, sessionId });
  }
  /** Streams NDJSON progress events from the orchestrator. */
  async stream(
    prompt: string | null,
    sessionId: string | undefined,
    onEvent: (e: StreamEvent) => void,
    approval?: ApprovalDecision,
    input?: InputAnswer,
    investigationOnly = false
  ): Promise<void> {
    const token = await this.auth.token();
    const res = await fetch(`${this.base}/chat/stream`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: `Bearer ${token}` } : {}) },
      body: JSON.stringify({ prompt, sessionId, approval, input, investigationOnly })
    });
    if (res.status === 401) this.auth.expired();
    if (!res.ok || !res.body) {
      const body = await res.json().catch(() => null);
      throw new ChatError(body?.error ?? (res.status === 401 ? 'Your sign-in has expired. Please sign in again.' : null) ?? `Request failed (${res.status})`, res.status);
    }
    const reader = res.body.getReader();
    const decoder = new TextDecoder();
    let buffer = '';
    const flush = (line: string) => { if (line.trim()) onEvent(JSON.parse(line) as StreamEvent); };
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      buffer += decoder.decode(value, { stream: true });
      const lines = buffer.split('\n');
      buffer = lines.pop() ?? '';
      lines.forEach(flush);
    }
    flush(buffer);
  }
  deleteSession(id: string): Observable<void> {
    return this.http.delete<void>(`${this.base}/sessions/${id}`);
  }
}
