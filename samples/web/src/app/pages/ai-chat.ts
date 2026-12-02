import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';

/** Only reachable when the ai_chat flag is on (see app.routes.ts). */
@Component({
  selector: 'app-ai-chat',
  imports: [RouterLink],
  template: `
    <h2>AI chat</h2>
    <p>This route is guarded by the ai_chat flag of your tenant.</p>
    <a routerLink="/cash-register">Back</a>
  `,
})
export class AiChat {}
