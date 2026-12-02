import { Injectable, signal } from '@angular/core';

/** The shared deployment. Sign-in always starts here. */
export const DEFAULT_API_URL = 'http://localhost:5080';

/**
 * Which API this tenant talks to. A tenant of a dedicated deployment (tier 3) lives on another host:
 * the shared API answers 421 with that host's apiUrl, and the app switches to it.
 */
@Injectable({ providedIn: 'root' })
export class Api {
  private readonly _baseUrl = signal(DEFAULT_API_URL);
  readonly baseUrl = this._baseUrl.asReadonly();

  url(path: string): string {
    return `${this._baseUrl()}${path}`;
  }

  use(apiUrl: string): void {
    this._baseUrl.set(apiUrl.replace(/\/$/, ''));
  }

  reset(): void {
    this._baseUrl.set(DEFAULT_API_URL);
  }
}
