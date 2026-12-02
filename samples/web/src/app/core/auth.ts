import { HttpClient, HttpInterceptorFn } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { DEFAULT_API_URL } from './api';

/**
 * User session. The sample asks /dev/token for a token (only available in development);
 * a real app gets it from its sign-in flow.
 */
@Injectable({ providedIn: 'root' })
export class Auth {
  private readonly http = inject(HttpClient);
  private readonly _token = signal<string | null>(null);

  readonly token = this._token.asReadonly();
  readonly isSignedIn = computed(() => this._token() !== null);

  async signInAs(tenantId: number): Promise<void> {
    const r = await firstValueFrom(
      this.http.get<{ token: string }>(`${DEFAULT_API_URL}/dev/token`, { params: { tenant: tenantId } }),
    );
    this._token.set(r.token);
  }

  signOut(): void {
    this._token.set(null);
  }
}

/** Adds the token to every call. */
export const authInterceptor: HttpInterceptorFn = (req, next) => {
  const token = inject(Auth).token();
  return next(token ? req.clone({ setHeaders: { Authorization: `Bearer ${token}` } }) : req);
};
