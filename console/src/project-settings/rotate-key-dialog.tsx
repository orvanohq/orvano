import { announce } from "@/palette/store";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2, TriangleAlert } from "lucide-react";
import { useId, useState } from "react";

import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Label } from "@/components/ui/label";
import {
  ActionAlert,
  problemOf,
  type ActionProblem,
} from "@/members/action-alert";

import { rotateSigningKey, signingKeysKey } from "./signing-keys";

/**
 * "Rotate key" (spec 0016, AC-21): new tokens are signed with a new key at once, and the old key keeps verifying for
 * about 20 minutes. "Revoke the previous key now" deletes every other key instead, for a leaked key; it warns that
 * every signed in user's access token stops working until their app refreshes it.
 */
export function RotateKeyDialog({
  project,
  open,
  onOpenChange,
  onCloseAutoFocus,
}: {
  project: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [revokePrevious, setRevokePrevious] = useState(false);
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<ActionProblem | null>(null);

  const close = () => {
    setRevokePrevious(false);
    setProblem(null);
    onOpenChange(false);
  };

  const submit = async () => {
    setProblem(null);
    setBusy(true);
    try {
      await rotateSigningKey(project, revokePrevious);
      await client.invalidateQueries({ queryKey: signingKeysKey(project) });
      announce("Signing key rotated.");
      close();
    } catch (error) {
      setProblem(problemOf(error));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog open={open} onOpenChange={(next) => !next && !busy && close()}>
      <DialogContent onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader>
          <DialogTitle>Rotate signing key?</DialogTitle>
          <DialogDescription>
            New access tokens are signed with a new key at once. The old key
            keeps verifying tokens for about 20 minutes, so signed in users
            notice nothing.
          </DialogDescription>
        </DialogHeader>
        <div className="flex flex-col gap-3">
          <div className="flex items-start gap-2">
            <Checkbox
              id={`${id}-revoke`}
              checked={revokePrevious}
              aria-describedby={revokePrevious ? `${id}-warning` : undefined}
              onCheckedChange={(on) => setRevokePrevious(on === true)}
              className="mt-0.5"
            />
            <Label htmlFor={`${id}-revoke`} className="text-small font-normal">
              Revoke the previous key now (use this if the key leaked)
            </Label>
          </div>
          {revokePrevious && (
            <p
              id={`${id}-warning`}
              className="flex items-start gap-2 rounded-md border border-warning bg-warning-subtle p-3 text-small text-ink"
            >
              <TriangleAlert
                aria-hidden="true"
                className="mt-0.5 size-4 shrink-0 text-warning"
              />
              Every signed in user&apos;s access token stops working until their
              app refreshes it.
            </p>
          )}
        </div>
        <ActionAlert problem={problem} />
        <DialogFooter>
          <Button
            type="button"
            variant="secondary"
            onClick={close}
            disabled={busy}
          >
            Cancel
          </Button>
          <Button
            type="button"
            variant={revokePrevious ? "destructive" : "default"}
            onClick={() => void submit()}
            disabled={busy}
          >
            {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
            {revokePrevious ? "Rotate and revoke" : "Rotate key"}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
