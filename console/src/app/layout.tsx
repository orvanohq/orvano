import type { Metadata } from "next";

import "@fontsource/ibm-plex-sans/latin-400.css";
import "@fontsource/ibm-plex-sans/latin-500.css";
import "@fontsource/ibm-plex-sans/latin-600.css";
import "@fontsource/ibm-plex-mono/latin-400.css";
import "@fontsource/ibm-plex-mono/latin-500.css";
import "@fontsource/ibm-plex-mono/latin-600.css";
import "./globals.css";

import { SessionGate } from "@/auth/session-gate";
import { Providers } from "@/shell/providers";
import { SkipLink } from "@/shell/skip-link";
import { themeScript } from "@/shell/theme-script";

export const metadata: Metadata = {
  title: { template: "%s · Orvano", default: "Orvano" },
  description: "The Orvano console.",
};

/**
 * Every page shares the skip link, the providers and the session gate (spec 0010). The `(console)` pages add the
 * top bar, the rail slot and `main#main` (spec 0003, "Layout ownership"); the `(entry)` pages, setup and sign in,
 * have their own frame.
 */
export default function RootLayout({ children }: LayoutProps<"/">) {
  return (
    // The head script sets data-theme before the first frame; next-themes takes over once React hydrates.
    <html lang="en" suppressHydrationWarning>
      <head>
        <script dangerouslySetInnerHTML={{ __html: themeScript }} />
      </head>
      <body>
        <SkipLink />
        <Providers>
          <SessionGate>{children}</SessionGate>
        </Providers>
      </body>
    </html>
  );
}
