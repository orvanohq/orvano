import { useQueryClient } from "@tanstack/react-query";
import { KeyRound, LogOut, MonitorSmartphone } from "lucide-react";
import { useRef, useState } from "react";
import { OrvanoApiError } from "orvano";

import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";

import { usePaletteAction } from "@/palette/intent";

import { ChangePasswordDialog } from "./change-password-dialog";
import { FormAlert, type FormMessage } from "./form-problems";
import { sessionKey, signOut, useEndSession, useSession } from "./session";

/** Up to two initials from a name, for the menu button. */
export function initials(name: string): string {
  const parts = name.trim().split(/\s+/).filter(Boolean);
  const letters =
    parts.length > 1 ? [parts[0], parts[parts.length - 1]] : parts;
  return letters.map((p) => [...p][0]?.toUpperCase() ?? "").join("") || "?";
}

/**
 * The account menu at the right of the top bar (spec 0010, AC-16): the name and email, change password, sign out,
 * and sign out everywhere (after a confirm). A sign out that answers `401` counts as done.
 */
export function AccountMenu() {
  const session = useSession();
  const client = useQueryClient();
  const endSession = useEndSession();
  const trigger = useRef<HTMLButtonElement>(null);
  const [dialog, setDialog] = useState<"password" | "everywhere" | null>(null);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<FormMessage | null>(null);
  const account = session?.account.id;

  async function run(everywhere: boolean) {
    setBusy(true);
    setFailure(null);
    try {
      await signOut(everywhere, account);
      setDialog(null);
      endSession();
    } catch (error) {
      setFailure({
        title: "Could not sign out",
        body:
          error instanceof OrvanoApiError
            ? error.detail
            : "Orvano could not be reached. Try again.",
      });
      setDialog("everywhere");
      setBusy(false);
    }
  }

  const askEverywhere = () => {
    setFailure(null);
    setDialog("everywhere");
  };

  // The command palette's account actions run the menu items' own functions (spec 0088, AC-12).
  usePaletteAction("account.change_password", () => setDialog("password"), {
    enabled: true,
  });
  usePaletteAction("account.sign_out", () => void run(false), {
    enabled: !busy,
  });
  usePaletteAction("account.sign_out_everywhere", askEverywhere, {
    enabled: true,
  });

  if (!session) {
    return null;
  }

  const { name, email } = session.account;

  const returnFocus = (event: Event) => {
    event.preventDefault();
    trigger.current?.focus();
  };

  return (
    <>
      {/* Not modal: a modal menu hides the page with aria-hidden while its links stay focusable. */}
      <DropdownMenu modal={false}>
        <DropdownMenuTrigger asChild>
          <Button ref={trigger} variant="ghost" size="icon">
            <span
              aria-hidden="true"
              className="flex size-7 items-center justify-center rounded-full bg-brand-subtle text-small font-semibold text-brand-ink"
            >
              {initials(name)}
            </span>
            <span className="sr-only">Account: {name}</span>
          </Button>
        </DropdownMenuTrigger>
        <DropdownMenuContent align="end" className="w-64">
          <DropdownMenuLabel className="flex flex-col gap-0.5">
            <span className="truncate text-body-strong text-ink">{name}</span>
            <span className="truncate text-small font-normal text-ink-muted">
              {email}
            </span>
          </DropdownMenuLabel>
          <DropdownMenuSeparator />
          <DropdownMenuItem onSelect={() => setDialog("password")}>
            <KeyRound aria-hidden="true" />
            Change password
          </DropdownMenuItem>
          <DropdownMenuSeparator />
          <DropdownMenuItem disabled={busy} onSelect={() => void run(false)}>
            <LogOut aria-hidden="true" />
            Sign out
          </DropdownMenuItem>
          <DropdownMenuItem disabled={busy} onSelect={askEverywhere}>
            <MonitorSmartphone aria-hidden="true" />
            Sign out everywhere
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>

      <ChangePasswordDialog
        open={dialog === "password"}
        onOpenChange={(open) => setDialog(open ? "password" : null)}
        onCloseAutoFocus={returnFocus}
        onChanged={() =>
          void client.invalidateQueries({ queryKey: sessionKey })
        }
      />

      <Dialog
        open={dialog === "everywhere"}
        onOpenChange={(open) => setDialog(open ? "everywhere" : null)}
      >
        <DialogContent onCloseAutoFocus={returnFocus}>
          <DialogHeader>
            <DialogTitle>Sign out everywhere?</DialogTitle>
            <DialogDescription>
              Every session of {email} ends, on this device and all others. You
              will sign in again here.
            </DialogDescription>
          </DialogHeader>
          <FormAlert message={failure} />
          <DialogFooter>
            <Button
              variant="secondary"
              onClick={() => setDialog(null)}
              disabled={busy}
            >
              Cancel
            </Button>
            <Button
              variant="destructive"
              onClick={() => void run(true)}
              disabled={busy}
            >
              {busy ? "Signing out…" : "Sign out everywhere"}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    </>
  );
}
