import { CurrencyPipe, DatePipe, JsonPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { Component, OnInit, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { Api } from '../core/api';
import { FeatureFlags } from '../core/feature-flags';
import { IfFlag } from '../core/if-flag';

interface Sale {
  id: number;
  description: string;
  amount: number;
  soldAt: string;
}

@Component({
  selector: 'app-cash-register',
  imports: [IfFlag, RouterLink, JsonPipe, CurrencyPipe, DatePipe],
  template: `
    @let c = flags.context();
    @if (c) {
      <h2>{{ c.name }}</h2>
      <p>Tenant {{ c.tenantId }} · tier {{ c.tier }} · plan {{ c.plan }} · API {{ api.baseUrl() }}</p>

      <h3>Sales</h3>
      <p>Only this tenant's rows: the API never filters by hand, row-level security does.</p>
      <ul>
        @for (s of sales(); track s.id) {
          <li>{{ s.soldAt | date: 'short' }} · {{ s.description }} · {{ s.amount | currency }}</li>
        } @empty {
          <li>No sales.</li>
        }
      </ul>

      <h3>Cash register</h3>
      <!-- The screen changes with the flag... -->
      <button *ifFlag="'new_cash_close'" class="new" (click)="close()">Close register (new)</button>
      @if (!flags.isEnabled('new_cash_close')) {
        <button (click)="close()">Close register</button>
      }
      <!-- ...and a whole route can sit behind another flag. -->
      <a *ifFlag="'ai_chat'" routerLink="/ai-chat">Open AI chat</a>

      @if (message()) { <p><strong>API:</strong> {{ message() }}</p> }

      <h3>Flags received in /me/context</h3>
      <pre>{{ c.flags | json }}</pre>
      <button (click)="flags.load()">Request /me/context again</button>
    }
  `,
  styles: `.new { background: #2f6fb3; color: white; }`,
})
export class CashRegister implements OnInit {
  protected readonly flags = inject(FeatureFlags);
  private readonly http = inject(HttpClient);
  protected readonly api = inject(Api);
  readonly sales = signal<Sale[]>([]);
  readonly message = signal('');

  async ngOnInit(): Promise<void> {
    this.sales.set(await firstValueFrom(this.http.get<Sale[]>(this.api.url('/sales'))));
  }

  async close(): Promise<void> {
    // The backend checks the same flag again; the button is only the visible side.
    const r = await firstValueFrom(this.http.post<{ message: string }>(this.api.url('/cash-register/close'), {}));
    this.message.set(r.message);
  }
}
