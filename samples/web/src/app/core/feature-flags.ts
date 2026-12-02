import { DOCUMENT } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { Injectable, OnDestroy, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { API_URL } from './api';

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
    this._context.set(await firstValueFrom(this.http.get<TenantContext>(`${API_URL}/me/context`)));
    clearInterval(this.timer);
    this.timer = setInterval(() => void this.load(), REFRESH_MS);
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
