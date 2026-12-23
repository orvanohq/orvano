import { readFileSync } from "node:fs";

import { expect, test } from "@playwright/test";

/** What the design tokens promise, computed from `tokens.json` itself (spec 0098, AC-14). */

type Token = { name: string; value: { light: string; dark: string } };

function colours(node: unknown, found = new Map<string, Token>()) {
  if (Array.isArray(node)) {
    node.forEach((item) => colours(item, found));
  } else if (node !== null && typeof node === "object") {
    const { name, value } = node as Partial<Token>;
    if (name && value && typeof value === "object" && "light" in value) {
      found.set(name, node as Token);
    }
    Object.values(node).forEach((item) => colours(item, found));
  }
  return found;
}

/** WCAG 2.2 relative luminance of `#RRGGBB`. */
function luminance(hex: string) {
  const [r, g, b] = [1, 3, 5].map((at) => {
    const channel = parseInt(hex.slice(at, at + 2), 16) / 255;
    return channel <= 0.04045
      ? channel / 12.92
      : ((channel + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r! + 0.7152 * g! + 0.0722 * b!;
}

function contrast(a: string, b: string) {
  const [high, low] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (high! + 0.05) / (low! + 0.05);
}

const tokens = colours(
  JSON.parse(
    readFileSync(
      new URL("../../docs/design/design-system/tokens.json", import.meta.url),
      "utf8",
    ),
  ),
);

for (const theme of ["light", "dark"] as const) {
  for (const under of ["bg", "surface", "surface-subtle", "brand-subtle"]) {
    test(`a control's border stands out from ${under} in ${theme}`, () => {
      const border = tokens.get("border-strong")!.value[theme];
      expect(
        contrast(border, tokens.get(under)!.value[theme]),
      ).toBeGreaterThanOrEqual(3);
    });
  }
}
