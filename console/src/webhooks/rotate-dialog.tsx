"use client";

import { useMutation, useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState } from "react";
import type { Webhook } from "@orvano/management";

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
  ActionAlert,
  problemOf,
  type ActionProblem,
} from "@/members/action-alert";
import { ApiKeySecret } from "@/project-settings/api-key-secret";

import { graceChoices, rotateSecret, webhooksKey } from "./webhooks";

/**
 * "Rotate secret" (spec 0057, AC-17, AC-23): how long the old secret keeps signing beside the new one, 24 hours
 * first; then the new secret, shown once. While it shows only "Done" closes the dialog.
 */
export function RotateDialog({
  project,
  webhook,
  onClose,
  onCloseAutoFocus,
}: {
  project: string;
  webhook: Webhook | null;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [grace, setGrace] = useState<string>(graceChoices[0].value);
  const [secret, setSecret] = useState<string | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const rotate = useMutation({
    mutationFn: (target: Webhook) =>
      rotateSecret(project, target.id, Number(grace)),
    gcTime: 0,
  });

  const close = () => {
    setGrace(graceChoices[0].value);
    setSecret(null);
    setProblem(null);
    rotate.reset();
    onClose();
  };

  const change = (next: boolean) => {
    if (next || rotate.isPending || secret !== null) {
      return;
    }
    close();
  };

  const submit = async (event: React.FormEvent) => {
    event.preventDefault();
    if (!webhook) {
      return;
    }
    setProblem(null);
    try {
      const rotated = await rotate.mutateAsync(webhook);
      await client.invalidateQueries({ queryKey: webhooksKey(project) });
      setSecret(rotated.secret ?? "");
    } catch (error) {
      setProblem(problemOf(error));
    }
  };

  return (
    <Dialog open={webhook !== null} onOpenChange={change}>
      <DialogContent
        className="max-w-lg"
        showCloseButton={secret === null}
        onEscapeKeyDown={(event) => secret !== null && event.preventDefault()}
        onInteractOutside={(event) => secret !== null && event.preventDefault()}
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <DialogHeader>
          <DialogTitle>
            {secret === null
              ? "Rotate the signing secret?"
              : "Your new signing secret"}
          </DialogTitle>
          <DialogDescription>
            {secret === null
              ? `A new secret signs every request to ${webhook?.url ?? ""}. Keep the old one signing too while your server switches.`
              : "Copy the new secret into your server's settings now."}
          </DialogDescription>
        </DialogHeader>
        {secret !== null ? (
          <>
            <ApiKeySecret
              secret={secret}
              label="Signing secret"
              noun="secret"
            />
            <DialogFooter>
              <Button type="button" onClick={close}>
                Done
              </Button>
            </DialogFooter>
          </>
        ) : (
          <form
            onSubmit={(e) => void submit(e)}
            className="flex flex-col gap-4"
          >
            <fieldset className="flex flex-col gap-2">
              <legend className="mb-1 text-small font-medium text-ink">
                Old secret keeps signing for
              </legend>
              {graceChoices.map((choice) => (
                <label
                  key={choice.value}
                  className="flex items-center gap-2 text-small text-ink"
                >
                  <input
                    type="radio"
                    name={`${id}-grace`}
                    value={choice.value}
                    checked={grace === choice.value}
                    onChange={() => setGrace(choice.value)}
                    className="size-4 accent-primary"
                  />
                  {choice.label}
                </label>
              ))}
            </fieldset>
            <ActionAlert problem={problem} />
            <DialogFooter>
              <Button
                type="button"
                variant="secondary"
                onClick={() => change(false)}
                disabled={rotate.isPending}
              >
                Cancel
              </Button>
              <Button type="submit" disabled={rotate.isPending}>
                {rotate.isPending && (
                  <Loader2 aria-hidden="true" className="animate-spin" />
                )}
                Rotate secret
              </Button>
            </DialogFooter>
          </form>
        )}
      </DialogContent>
    </Dialog>
  );
}
