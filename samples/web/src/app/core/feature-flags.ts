import { DOCUMENT } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, OnDestroy, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { Api } from './api';
import { Auth } from './auth';

/** What GET /me/context returns. */
export interface TenantContext {
  tenantId: number;
  name: string;
  tier: number;
  plan: string;
  apiUrl: string | null;
  flags: Record<string, boolean>;
}

/** How often /me/context is requested again while the app is open. */
const REFRESH_MS = 5 * 60 * 1000;

/**
 * Feature flags in the frontend. The frontend never evaluates rules and never talks to the
 * flag provider: it only keeps the result the backend computed for the tenant in the token.
 */
@Injectable({ providedIn: 'root' })
export class FeatureFlags implements OnDestroy {
  private readonly http = inject(HttpClient);
  private readonly api = inject(Api);
  private readonly auth = inject(Auth);
  private readonly document = inject(DOCUMENT);
  private readonly _context = signal<TenantContext | null>(null);
  private timer?: ReturnType<typeof setInterval>;

  readonly context = this._context.asReadonly();
  readonly flags = computed(() => this._context()?.flags ?? {});

  private readonly onVisible = () => {
    if (this.document.visibilityState === 'visible' && this._context()) void this.load();
  };

  constructor() {
    // Coming back to the foreground (a minimized POS, for example) refreshes the flags.
    this.document.addEventListener('visibilitychange', this.onVisible);
  }

  /** Called after sign-in and when the user switches tenant. */
  async load(): Promise<void> {
    this._context.set(await this.fetchContext());
    clearInterval(this.timer);
    this.timer = setInterval(() => void this.load(), REFRESH_MS);
  }

  /** 421 = the tenant lives in another deployment: switch to its apiUrl and ask again. */
  private async fetchContext(): Promise<TenantContext> {
    try {
      return await firstValueFrom(this.http.get<TenantContext>(this.api.url('/me/context')));
    } catch (e) {
      if (e instanceof HttpErrorResponse && e.status === 421 && e.error?.apiUrl) {
        this.api.use(e.error.apiUrl);
        await this.auth.reissueFor(e.error.apiUrl); // the token is valid only for the deployment it was issued for
        return await firstValueFrom(this.http.get<TenantContext>(this.api.url('/me/context')));
      }
      throw e;
    }
  }

  /** true only when the backend said true. An unknown flag is off. */
  isEnabled(key: string): boolean {
    return this.flags()[key] === true;
  }

  clear(): void {
    clearInterval(this.timer);
    this._context.set(null);
  }

  ngOnDestroy(): void {
    clearInterval(this.timer);
    this.document.removeEventListener('visibilitychange', this.onVisible);
  }
}
