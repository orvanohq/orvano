import type { Metadata } from "next";
import Link from "next/link";
import type { ReactNode } from "react";
import { OrvanoProvider } from "orvano/next";

import "./globals.css";

export const metadata: Metadata = {
  title: "Orvano and Next.js",
  description: "Sign in with Orvano and read data on the server.",
};

export default function RootLayout({ children }: { children: ReactNode }) {
  return (
    <html lang="en">
      <body>
        <OrvanoProvider>
          <header>
            <nav aria-label="Main">
              <Link href="/">Home</Link>
              <Link href="/account">Account</Link>
              <Link href="/notes">Notes</Link>
              <Link href="/sign-in">Sign in</Link>
              <Link href="/about">About</Link>
            </nav>
          </header>
          <main>{children}</main>
        </OrvanoProvider>
      </body>
    </html>
  );
}
