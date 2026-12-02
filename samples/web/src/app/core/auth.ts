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
  private tenantId: number | null = null;

  readonly token = this._token.asReadonly();
  readonly isSignedIn = computed(() => this._token() !== null);

  async signInAs(tenantId: number, apiUrl: string = DEFAULT_API_URL): Promise<void> {
    const r = await firstValueFrom(
      this.http.get<{ token: string }>(`${apiUrl}/dev/token`, { params: { tenant: tenantId } }),
    );
    this.tenantId = tenantId;
    this._token.set(r.token);
  }

  /**
   * Each deployment only accepts tokens issued for it (audience). When the tenant lives in another
   * deployment, the sample asks that deployment for a token. A real app asks its sign-in service,
   * which knows the tenant's deployment and issues the token for it.
   */
  async reissueFor(apiUrl: string): Promise<void> {
    if (this.tenantId !== null) await this.signInAs(this.tenantId, apiUrl);
  }

  signOut(): void {
    this.tenantId = null;
    this._token.set(null);
  }
}

/** Adds the token to every call. */
export const authInterceptor: HttpInterceptorFn = (req, next) => {
  const token = inject(Auth).token();
  return next(token ? req.clone({ setHeaders: { Authorization: `Bearer ${token}` } }) : req);
};
