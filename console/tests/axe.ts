import Axe from "@axe-core/playwright";
import type { Page } from "@playwright/test";

/**
 * The one way the tests run axe (spec 0098, *Browsers in CI*). It scans on Chromium only: injecting axe crashes
 * Playwright's Firefox build, and its rules read the DOM and computed styles, so another browser finds nothing more.
 * Elsewhere a scan finds nothing, and the rest of the test still runs.
 */
export class AxeBuilder extends Axe {
  private readonly scans: boolean;

  constructor(options: { page: Page }) {
    super(options);
    this.scans =
      options.page.context().browser()?.browserType().name() === "chromium";
  }

  override async analyze() {
    return this.scans
      ? super.analyze()
      : ({
          violations: [],
          passes: [],
          incomplete: [],
          inapplicable: [],
        } as unknown as Awaited<ReturnType<Axe["analyze"]>>);
  }
}
