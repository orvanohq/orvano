import type { ReactNode } from "react";

import { RoleChangeNotice } from "@/auth/role-change-notice";

import { Rail } from "./rail";
import { TopBar } from "./top-bar";

/**
 * The console's chrome (spec 0003, "Layout ownership"): the top bar, the rail slot and `main#main`. The `(console)`
 * pages and the not found page use it; the setup and sign in screens have their own (spec 0010).
 */
export function ConsoleShell({ children }: { children: ReactNode }) {
  return (
    <div className="flex min-h-svh flex-col">
      <TopBar />
      <div className="flex flex-1">
        <Rail />
        <main
          id="main"
          tabIndex={-1}
          className="min-w-0 flex-1 p-6 outline-none"
        >
          <RoleChangeNotice />
          {children}
        </main>
      </div>
    </div>
  );
}
