import { defineConfig, globalIgnores } from "eslint/config";
import jsxA11y from "eslint-plugin-jsx-a11y";
import react from "eslint-plugin-react";
import reactHooks from "eslint-plugin-react-hooks";
import globals from "globals";
import { createRequire } from "node:module";
import tseslint from "typescript-eslint";

// eslint-plugin-react's "detect" breaks on ESLint 10, so name the installed React version.
const reactVersion = createRequire(import.meta.url)(
  "react/package.json",
).version;

/*
 * The console's lint rules (spec 0074, AC-10): exactly the rules `eslint-config-next` (core web vitals plus
 * TypeScript) turned on for this code, as `eslint --print-config` showed them on 2026-12-14, minus the `@next/next`
 * rules and `import/no-anonymous-default-export`:
 *   typescript-eslint recommended (which also turns on no-var, prefer-const, prefer-rest-params, prefer-spread),
 *   with `no-explicit-any` an error (AGENTS.md: strict, no `any`);
 *   the 17 `react` rules and the 16 `react-hooks` rules (the React Compiler rules included) below;
 *   the 6 `jsx-a11y` rules below, as warnings, which `--max-warnings 0` turns into failures.
 * Plus `no-restricted-imports`: no Next.js, React Router only through `src/router/`, and `cn` only through
 * `@/lib/utils`.
 */
const reactRules = {
  "react/display-name": "error",
  "react/jsx-key": "error",
  "react/jsx-no-comment-textnodes": "error",
  "react/jsx-no-duplicate-props": "error",
  "react/jsx-no-undef": "error",
  "react/jsx-uses-react": "error",
  "react/jsx-uses-vars": "error",
  "react/no-children-prop": "error",
  "react/no-danger-with-children": "error",
  "react/no-deprecated": "error",
  "react/no-direct-mutation-state": "error",
  "react/no-find-dom-node": "error",
  "react/no-is-mounted": "error",
  "react/no-render-return-value": "error",
  "react/no-string-refs": "error",
  "react/no-unescaped-entities": "error",
  "react/require-render-return": "error",
};

const hookRules = {
  "react-hooks/rules-of-hooks": "error",
  "react-hooks/exhaustive-deps": "warn",
  "react-hooks/static-components": "error",
  "react-hooks/use-memo": "error",
  "react-hooks/preserve-manual-memoization": "error",
  "react-hooks/incompatible-library": "warn",
  "react-hooks/immutability": "error",
  "react-hooks/globals": "error",
  "react-hooks/refs": "error",
  "react-hooks/set-state-in-effect": "error",
  "react-hooks/error-boundaries": "error",
  "react-hooks/purity": "error",
  "react-hooks/set-state-in-render": "error",
  "react-hooks/unsupported-syntax": "warn",
  "react-hooks/config": "error",
  "react-hooks/gating": "error",
};

const a11yRules = {
  "jsx-a11y/alt-text": ["warn", { elements: ["img"], img: ["Image"] }],
  "jsx-a11y/aria-props": "warn",
  "jsx-a11y/aria-proptypes": "warn",
  "jsx-a11y/aria-unsupported-elements": "warn",
  "jsx-a11y/role-has-required-aria-props": "warn",
  "jsx-a11y/role-supports-aria-props": "warn",
};

const nextImports = [
  { name: "next", message: "The console runs on Vite (spec 0074)." },
  {
    name: "next-themes",
    message: "Use ThemeProvider and useTheme from @/shell/theme.",
  },
];
const nextPatterns = [
  {
    group: ["next/*"],
    message: "The console runs on Vite (spec 0074). Use @/router/navigation.",
  },
];

export default defineConfig([
  globalIgnores(["out/**", "test-results/**", "playwright-report/**"]),
  ...tseslint.configs.recommended,
  {
    files: ["**/*.{js,mjs,cjs,ts,tsx,mts}"],
    plugins: { react, "react-hooks": reactHooks, "jsx-a11y": jsxA11y },
    languageOptions: {
      globals: { ...globals.browser, ...globals.node },
      parserOptions: { ecmaFeatures: { jsx: true } },
    },
    settings: { react: { version: reactVersion } },
    rules: {
      ...reactRules,
      ...hookRules,
      ...a11yRules,
      "@typescript-eslint/no-explicit-any": "error",
      "no-restricted-imports": [
        "error",
        {
          paths: [
            ...nextImports,
            {
              name: "react-router",
              message:
                "Use @/router/navigation; only src/router/ imports React Router.",
            },
            {
              name: "react-router-dom",
              message:
                "Use @/router/navigation; only src/router/ imports React Router.",
            },
            {
              name: "cn",
              message:
                "Use cn from @/lib/utils, which knows the type scale (text-body, text-small).",
            },
          ],
          patterns: nextPatterns,
        },
      ],
    },
  },
  {
    // The router adapter is the one place that talks to React Router.
    files: ["src/router/**"],
    rules: {
      "no-restricted-imports": [
        "error",
        { paths: nextImports, patterns: nextPatterns },
      ],
    },
  },
]);
