// @ts-check
// Every Expressive Code option for the docs (spec 0004, "Code blocks"). These live here, never in
// astro.config.mjs: <Code> refuses an Astro config that holds function options such as
// customizeTheme, which would break every <Sample>.
import { defineEcConfig } from "@astrojs/starlight/expressive-code";
// A static import, so the value travels with the bundle when Astro prerenders a page.
import tokens from "../docs/design/design-system/tokens.json" with { type: "json" };

const surfaceSubtle = tokens.color.tokens.find(
  (token) => token.name === "surface-subtle",
);
if (!surfaceSubtle) {
  throw new Error("tokens.json has no surface-subtle colour.");
}

export default defineEcConfig({
  themes: ["github-dark", "github-light"],
  styleOverrides: {
    borderRadius: "var(--radius-md)",
    borderColor: "var(--border)",
    codeFontFamily: "var(--font-mono)",
    codeFontSize: "var(--text-mono)",
    // The line under the title tab and the terminal title bar is the same border hairline as the
    // frame. Left to the GitHub themes, it is a bright grey that ignores the site's theme.
    frames: {
      frameBoxShadowCssValue: "none",
      editorTabBarBorderBottomColor: "var(--border)",
      editorActiveTabIndicatorTopColor: "transparent",
      editorActiveTabIndicatorBottomColor: "transparent",
      terminalTitlebarBorderBottomColor: "var(--border)",
    },
  },
  // The editor, the title tab and the terminal frame all sit on surface-subtle, so the contrast
  // correction (minSyntaxHighlightingColorContrast) measures against the real background.
  customizeTheme(theme) {
    const background = surfaceSubtle.value[theme.type];
    for (const key of [
      "editor.background",
      "terminal.background",
      "editorGroupHeader.tabsBackground",
      "tab.activeBackground",
      "titleBar.activeBackground",
    ]) {
      theme.colors[key] = background;
    }
    return theme;
  },
});
