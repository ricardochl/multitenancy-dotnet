import { Directive, TemplateRef, ViewContainerRef, effect, inject, input } from '@angular/core';
import { CanMatchFn } from '@angular/router';
import { FeatureFlags } from './feature-flags';

/**
 * Renders the block only when the flag is on:
 *   <button *ifFlag="'new_cash_close'">New closing</button>
 * Updates itself when new flags arrive (signals).
 */
@Directive({ selector: '[ifFlag]' })
export class IfFlag {
  readonly ifFlag = input.required<string>();

  private readonly flags = inject(FeatureFlags);
  private readonly template = inject(TemplateRef<unknown>);
  private readonly container = inject(ViewContainerRef);
  private shown = false;

  constructor() {
    effect(() => {
      const show = this.flags.isEnabled(this.ifFlag());
      if (show && !this.shown) this.container.createEmbeddedView(this.template);
      if (!show && this.shown) this.container.clear();
      this.shown = show;
    });
  }
}

/** Blocks a whole route when the flag is off: canMatch: [flagGuard('ai_chat')] */
export const flagGuard =
  (key: string): CanMatchFn =>
  () =>
    inject(FeatureFlags).isEnabled(key);
