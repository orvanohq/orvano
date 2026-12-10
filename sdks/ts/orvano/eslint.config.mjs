import { defineConfig, globalIgnores } from "eslint/config";
import js from "@eslint/js";
import tseslint from "typescript-eslint";
import globals from "globals";

const nodeModules = {
  group: ["node:*"],
  message: "The SDK runs outside Node too.",
};
const allowedEnv =
  "ORVANO_URL|NEXT_PUBLIC_ORVANO_URL|NEXT_PUBLIC_ORVANO_PROJECT|ORVANO_FORWARDING_KEY";
const clientOnly = [
  nodeModules,
  {
    regex: "^next(/(?!navigation\\.js$).*)?$",
    message: "Client modules import next/navigation.js only from Next.",
  },
  {
    group: ["react-dom", "react-dom/*"],
    message: "The helpers need React only.",
  },
];

// typescript-eslint's strict type checked rules on the hand written files (spec 0019, AC-17). The SDK itself runs in
// browsers, React Native, Deno and edge workers, so `src/` may use no Node module, Node global or console.
export default defineConfig([
  js.configs.recommended,
  ...tseslint.configs.strictTypeChecked,
  {
    languageOptions: {
      parserOptions: {
        projectService: true,
        tsconfigRootDir: import.meta.dirname,
      },
    },
    rules: {
      "@typescript-eslint/restrict-template-expressions": [
        "error",
        { allowNumber: true },
      ],
    },
  },
  {
    files: ["src/**/*.ts"],
    rules: {
      "no-console": "error",
      // An abort rejects with the signal's own reason, whatever the caller made it.
      "@typescript-eslint/prefer-promise-reject-errors": [
        "error",
        { allowThrowingAny: true, allowThrowingUnknown: true },
      ],
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            nodeModules,
            {
              group: [
                "next",
                "next/*",
                "react",
                "react/*",
                "react-dom",
                "react-dom/*",
              ],
              message:
                "Only src/next/ may import Next.js or React (spec 0023, AC-17).",
            },
          ],
        },
      ],
      "no-restricted-globals": [
        "error",
        ...["process", "Buffer", "require", "__dirname"].map((name) => ({
          name,
          message: "The SDK runs outside Node too.",
        })),
      ],
    },
  },
  // The React hooks (spec 0048, AC-17): React only, and the SDK core.
  {
    files: ["src/react.ts", "src/react/**/*.ts"],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            nodeModules,
            {
              group: ["next", "next/*", "react-dom", "react-dom/*"],
              message: "orvano/react imports React only (spec 0048, AC-17).",
            },
            {
              regex: "^\\.\\./(?!core/)|^\\./(?!react/)",
              message:
                "orvano/react imports its own modules and the core only.",
            },
          ],
        },
      ],
    },
  },
  // The Next.js helpers (spec 0023, AC-17): Next's file specifiers, React, and three environment variables.
  {
    files: ["src/next/**/*.ts"],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            nodeModules,
            {
              regex: "^next(/(?!(headers|server|navigation)\\.js$).*)?$",
              message:
                "Import next/headers.js, next/server.js or next/navigation.js: a bare Next specifier fails under Node ESM.",
            },
            {
              group: ["react-dom", "react-dom/*"],
              message: "The helpers need React only.",
            },
          ],
        },
      ],
      "no-restricted-globals": [
        "error",
        ...["Buffer", "require", "__dirname"].map((name) => ({
          name,
          message: "The SDK runs outside Node too.",
        })),
      ],
      "no-restricted-syntax": [
        "error",
        {
          selector:
            "Identifier[name='process']:not(MemberExpression[object.name='process'][property.name='env'] > .object, UnaryExpression[operator='typeof'] > .argument)",
          message: "src/next/ may read process.env only.",
        },
        {
          selector: `MemberExpression[object.object.name='process'][object.property.name='env']:not([computed=false][property.name=/^(${allowedEnv})$/])`,
          message: `src/next/ may read only ${allowedEnv.split("|").join(", ")}.`,
        },
      ],
    },
  },
  // The client entry and its modules: React and next/navigation.js, the core and the client services only.
  {
    files: ["src/next/client.ts"],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            ...clientOnly,
            {
              regex:
                "^\\./(?!client/)|^\\.\\./(?!core/|generated/client/|react/)",
              message:
                "The client entry imports src/next/client/, the core, the client services and the React hooks only.",
            },
          ],
        },
      ],
    },
  },
  {
    files: ["src/next/client/**/*.ts"],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            ...clientOnly,
            {
              regex: "^\\.\\./(?!\\.\\./(core|generated/client)/)",
              message:
                "Client modules import src/next/client/, the core and the client services only.",
            },
          ],
        },
      ],
    },
  },
  // The proxy and what it imports load in the proxy bundle: no React, no client or server component module.
  {
    files: [
      "src/next/proxy.ts",
      "src/next/config.ts",
      "src/next/cookies.ts",
      "src/next/jwt.ts",
      "src/next/refresh.ts",
    ],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            nodeModules,
            {
              regex: "^next(/(?!server\\.js$).*)?$",
              message: "The proxy imports next/server.js only.",
            },
            {
              group: ["react", "react/*", "react-dom", "react-dom/*"],
              message: "The proxy loads no React.",
            },
            {
              regex: "^\\./(client|provider|server|route-handlers)",
              message:
                "The proxy imports no client, provider, server client or route module.",
            },
          ],
        },
      ],
    },
  },
  {
    files: ["test/**/*.ts"],
    rules: {
      // node:test's `test()` answers a promise the runner tracks; tests build fakes and throw from them freely.
      "@typescript-eslint/no-floating-promises": [
        "error",
        {
          allowForKnownSafeCalls: [
            {
              from: "package",
              name: ["test", "describe"],
              package: "node:test",
            },
          ],
        },
      ],
      "@typescript-eslint/no-confusing-void-expression": "off",
      "@typescript-eslint/require-await": "off",
      "@typescript-eslint/only-throw-error": "off",
      "@typescript-eslint/no-non-null-assertion": "off",
    },
  },
  {
    files: ["**/*.mjs"],
    ...tseslint.configs.disableTypeChecked,
    languageOptions: {
      ...tseslint.configs.disableTypeChecked.languageOptions,
      globals: { ...globals.node },
    },
  },
  globalIgnores([
    "dist/**",
    "src/generated/**",
    "test/fixture/generated/**",
    // The golden file orvano types writes (spec 0036): compiled by typecheck, never linted or formatted.
    "test/types/orvano-types.ts",
  ]),
]);
