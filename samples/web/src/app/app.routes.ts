import { inject } from '@angular/core';
import { Routes } from '@angular/router';
import { Auth } from './core/auth';
import { flagGuard } from './core/if-flag';
import { AiChat } from './pages/ai-chat';
import { CashRegister } from './pages/cash-register';
import { SignIn } from './pages/sign-in';

const signedIn = () => inject(Auth).isSignedIn();

export const routes: Routes = [
  { path: '', component: SignIn },
  { path: 'cash-register', component: CashRegister, canMatch: [signedIn] },
  { path: 'ai-chat', component: AiChat, canMatch: [signedIn, flagGuard('ai_chat')] },
  { path: '**', redirectTo: '' },
];
