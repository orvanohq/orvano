// app/layout.tsx: one browser client for every client component.
import type { ReactNode } from "react";
import { OrvanoProvider } from "orvano/next";

export default function RootLayout({ children }: { children: ReactNode }) {
  return (
    <html lang="en">
      <body>
        <OrvanoProvider>{children}</OrvanoProvider>
      </body>
    </html>
  );
}
