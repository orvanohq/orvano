import { ConsoleShell } from "@/shell/console-shell";

/** Every page behind sign in: the top bar, the rail and `main#main`. */
export default function ConsoleLayout({ children }: LayoutProps<"/">) {
  return <ConsoleShell>{children}</ConsoleShell>;
}
