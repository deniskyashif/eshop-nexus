import { Injectable, signal } from '@angular/core';
import type { AccountInfo, PublicClientApplication } from '@azure/msal-browser';

export type AuthMode = 'None' | 'Development' | 'Entra';
export interface DevUser { id: string; name: string; roles: string[]; }
export interface AuthConfig {
  mode: AuthMode;
  users?: DevUser[];
  clientId?: string;
  authority?: string;
  scopes?: string[];
}
export interface SignedInUser { name: string; roles?: string[]; }

const DEV_KEY = 'nexus.devAuth';

/**
 * Signs the user in according to the orchestrator's Auth:Mode (GET /api/auth/config):
 * None — no sign-in; Development — pick a demo user, the orchestrator issues a token;
 * Entra — MSAL redirect sign-in, access tokens for the orchestrator API scope.
 */
@Injectable({ providedIn: 'root' })
export class AuthService {
  readonly config = signal<AuthConfig | null>(null);
  readonly user = signal<SignedInUser | null>(null);
  private devToken?: string;
  private msal?: PublicClientApplication;
  private account?: AccountInfo;

  get required() { return (this.config()?.mode ?? 'None') !== 'None'; }
  get ready() { return !this.required || !!this.user(); }

  async init(): Promise<void> {
    const res = await fetch('/api/auth/config');
    const config: AuthConfig = res.ok ? await res.json() : { mode: 'None' };
    this.config.set(config);

    if (config.mode === 'Development') {
      const saved = sessionStorage.getItem(DEV_KEY);
      if (saved) {
        const { token, user } = JSON.parse(saved);
        this.devToken = token;
        this.user.set(user);
      }
    } else if (config.mode === 'Entra') {
      // Loaded only in Entra mode to keep MSAL out of the initial bundle.
      const { PublicClientApplication } = await import('@azure/msal-browser');
      const msal = new PublicClientApplication({
        auth: { clientId: config.clientId!, authority: config.authority, redirectUri: location.origin },
        cache: { cacheLocation: 'sessionStorage' }
      });
      await msal.initialize();
      this.msal = msal;
      const result = await msal.handleRedirectPromise();
      this.account = result?.account ?? msal.getAllAccounts()[0];
      if (this.account) this.user.set({ name: this.account.name ?? this.account.username });
    }
  }

  async signIn(devUser?: string): Promise<void> {
    const config = this.config();
    if (config?.mode === 'Development' && devUser) {
      const res = await fetch('/api/auth/dev-token', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ user: devUser })
      });
      if (!res.ok) throw new Error(`Sign-in failed (${res.status})`);
      const body = await res.json();
      const user = { name: body.name, roles: body.roles };
      this.devToken = body.token;
      this.user.set(user);
      sessionStorage.setItem(DEV_KEY, JSON.stringify({ token: body.token, user }));
    } else if (config?.mode === 'Entra') {
      await this.msal!.loginRedirect({ scopes: config.scopes ?? [] });
    }
  }

  async signOut(): Promise<void> {
    this.user.set(null);
    this.devToken = undefined;
    sessionStorage.removeItem(DEV_KEY);
    if (this.msal && this.account) await this.msal.logoutRedirect({ account: this.account });
  }

  /** A bearer token for the orchestrator, or null when auth is off. */
  async token(): Promise<string | null> {
    const config = this.config();
    if (!config || config.mode === 'None') return null;
    if (config.mode === 'Development') return this.devToken ?? null;
    if (!this.msal || !this.account) return null;
    const request = { scopes: config.scopes ?? [], account: this.account };
    try {
      return (await this.msal.acquireTokenSilent(request)).accessToken;
    } catch (e) {
      const { InteractionRequiredAuthError } = await import('@azure/msal-browser');
      if (e instanceof InteractionRequiredAuthError) await this.msal.acquireTokenRedirect(request);
      throw e;
    }
  }

  /** Called when the orchestrator rejects the token (expired dev token, revoked session). */
  expired() {
    if (this.config()?.mode === 'Development') {
      sessionStorage.removeItem(DEV_KEY);
      this.devToken = undefined;
      this.user.set(null);
    }
  }
}
