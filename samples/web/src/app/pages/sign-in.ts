import { HttpErrorResponse } from '@angular/common/http';
import { Component, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { Auth } from '../core/auth';
import { Api } from '../core/api';
import { FeatureFlags } from '../core/feature-flags';

/** Stands in for the real sign-in: pick the tenant to sign in as. */
@Component({
  selector: 'app-sign-in',
  template: `
    <h2>Sign in as</h2>
    <p>Each tenant gets different data and different flags.</p>
    @for (t of tenants(); track t.id) {
      <button (click)="signIn(t.id)" [disabled]="busy()">{{ t.name }} ({{ t.id }})</button>
    }
    <p class="hint">
      Running the API with the <code>customer-hosted</code> profile? Use the tier 4 tenants instead.
      <button class="link" (click)="customerHosted.set(!customerHosted())">
        {{ customerHosted() ? 'Show shared deployment tenants' : 'Show customer-hosted tenants' }}
      </button>
    </p>
    @if (error()) { <p class="error">{{ error() }}</p> }
  `,
  styles: `
    button { display: block; margin: 6px 0; }
    .hint { margin-top: 24px; color: #555; }
    .link { display: inline; border: none; background: none; color: #2f6fb3; cursor: pointer; padding: 0; }
    .error { color: #b3261e; }
  `,
})
export class SignIn {
  private readonly auth = inject(Auth);
  private readonly flags = inject(FeatureFlags);
  private readonly router = inject(Router);
  private readonly api = inject(Api);

  readonly busy = signal(false);
  readonly error = signal('');
  readonly customerHosted = signal(false);

  private readonly shared = [
    { id: 5617, name: 'Fogon Grill (pilot, shared database)' },
    { id: 4100, name: 'Corner Store (shared database)' },
    { id: 7001, name: 'Restaurant Group (dedicated database)' },
    { id: 6001, name: 'Bodega Centro (tier 3, dedicated deployment on :5081)' },
    { id: 6002, name: 'Bodega Norte (tier 3, dedicated deployment on :5081)' },
    { id: 9999, name: 'Suspended Customer' },
  ];
  private readonly hosted = [
    { id: 8001, name: 'Downtown Branch (tier 4)' },
    { id: 8002, name: 'Airport Branch (tier 4)' },
  ];
  readonly tenants = () => (this.customerHosted() ? this.hosted : this.shared);

  async signIn(tenantId: number): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      this.api.reset();
      await this.auth.signInAs(tenantId);
      await this.flags.load(); // one call brings every flag
      await this.router.navigateByUrl('/cash-register');
    } catch (e) {
      this.auth.signOut();
      this.error.set(
        e instanceof HttpErrorResponse && e.status === 403
          ? 'The API rejected the tenant (403): unknown or suspended.'
          : `Could not reach the API at ${this.api.baseUrl()}. Is it running?`,
      );
    } finally {
      this.busy.set(false);
    }
  }
}
