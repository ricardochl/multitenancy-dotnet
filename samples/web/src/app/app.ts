import { Component, inject } from '@angular/core';
import { Router, RouterOutlet } from '@angular/router';
import { Auth } from './core/auth';
import { FeatureFlags } from './core/feature-flags';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet],
  template: `
    <header>
      <strong>multitenancy-dotnet · sample</strong>
      @if (auth.isSignedIn()) { <button (click)="signOut()">Sign out</button> }
    </header>
    <main><router-outlet /></main>
  `,
  styles: `
    header { display: flex; justify-content: space-between; padding: 12px 16px; border-bottom: 1px solid #ddd; }
    main { padding: 16px; max-width: 720px; }
  `,
})
export class App {
  protected readonly auth = inject(Auth);
  private readonly flags = inject(FeatureFlags);
  private readonly router = inject(Router);

  signOut(): void {
    this.auth.signOut();
    this.flags.clear();
    void this.router.navigateByUrl('/');
  }
}
