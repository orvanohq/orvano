import type { ReactNode } from "react";
import { OrvanoProvider } from "orvano/next";

export const metadata = { title: "Eval app" };

export default function RootLayout({ children }: { children: ReactNode }) {
  return (
    <html lang="en">
      <body>
        <OrvanoProvider>{children}</OrvanoProvider>
      </body>
    </html>
  );
}
