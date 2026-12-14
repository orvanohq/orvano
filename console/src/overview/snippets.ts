/**
 * The quick start the Overview shows (spec 0084, AC-16), in one place. Each install text is its SDK docs page's own
 * fenced block, word for word; a Playwright test reads the `.mdx` files and fails when one drifts. The code blocks take
 * only the server's address and the project's ID: an app SDK holds no key or token.
 */

/** What a quick start code block is filled with. */
export type QuickStartValues = {
  /** The server's origin, `mcp_setup.server_url`: what the SDKs take as `url` and `endpoint`. */
  serverUrl: string;
  /** The project's `prj_` ID. */
  project: string;
};

export type QuickStart = {
  id: "flutter" | "nextjs" | "typescript";
  name: string;
  /** The docs page under `website/src/content/docs/docs/sdks/`. */
  docsFile: string;
  guide: string;
  install: { label: string; file?: string; intro: string; text: string };
  code: {
    label: string;
    file?: string;
    intro: string;
    text: (values: QuickStartValues) => string;
  };
};

const docs = "https://orvano.dev/docs/sdks/";

export const quickStarts: readonly QuickStart[] = [
  {
    id: "flutter",
    name: "Flutter",
    docsFile: "flutter.mdx",
    guide: `${docs}flutter/`,
    install: {
      label: "Flutter dependency",
      file: "pubspec.yaml",
      intro:
        "Add the package to your app, with the version that matches your server.",
      text: "dependencies:\n  orvano_flutter: ^0.3.0-alpha.1",
    },
    code: {
      label: "Flutter setup",
      file: "lib/main.dart",
      intro: "Start Orvano before your first frame.",
      text: ({ serverUrl, project }) =>
        [
          "final orvano = await OrvanoFlutter.initialize(",
          `  endpoint: '${serverUrl}',`,
          `  project: '${project}',`,
          ");",
        ].join("\n"),
    },
  },
  {
    id: "nextjs",
    name: "Next.js",
    docsFile: "nextjs.mdx",
    guide: `${docs}nextjs/`,
    install: {
      label: "Next.js install command",
      intro: "Install the SDK in your app's folder.",
      text: "npm install orvano@next",
    },
    code: {
      label: "Next.js settings",
      file: ".env.local",
      intro: "Set these two variables before you build the app.",
      text: ({ serverUrl, project }) =>
        [
          `NEXT_PUBLIC_ORVANO_URL=${serverUrl}`,
          `NEXT_PUBLIC_ORVANO_PROJECT=${project}`,
        ].join("\n"),
    },
  },
  {
    id: "typescript",
    name: "TypeScript",
    docsFile: "typescript.mdx",
    guide: `${docs}typescript/`,
    install: {
      label: "TypeScript install command",
      intro: "Install the SDK in your app's folder.",
      text: "npm install orvano@next",
    },
    code: {
      label: "TypeScript setup",
      intro: "Make one client for your app.",
      text: ({ serverUrl, project }) =>
        [
          'import { createClient } from "orvano";',
          "",
          "const client = createClient({",
          `  url: "${serverUrl}",`,
          `  project: "${project}",`,
          "});",
        ].join("\n"),
    },
  },
];

/** Where the chosen tab is kept (not the address: it is a preference, not a view). */
export const quickStartStorageKey = "orvano:quickstart";
