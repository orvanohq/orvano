import { announce } from "@/palette/store";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState } from "react";
import type { ApiKey } from "@orvano/management";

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

import { ApiKeySecret } from "./api-key-secret";
import { apiKeysKey, graceChoices, rollApiKey } from "./api-keys";

/**
 * "Roll key" (spec 0013, AC-19): replaces a key with a new one of the same name and scopes, while the old one keeps
 * working for the chosen grace period (24 hours first). On `201` it shows the new secret once, like the create.
 */
export function RollKeyDialog({
  project,
  apiKey,
  onClose,
  onCloseAutoFocus,
}: {
  project: string;
  apiKey: ApiKey | null;
  onClose: () => void;
  /** Gives focus back to the control that opened the dialog, which is not a `DialogTrigger`. */
  onCloseAutoFocus: (event: Event) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [grace, setGrace] = useState(86400);
  const [secret, setSecret] = useState<string | null>(null);
  const [problem, setProblem] = useState<ActionProblem | null>(null);
  const roll = useMutation({
    mutationFn: (key: ApiKey) => rollApiKey(project, key.id, grace),
    gcTime: 0,
  });

  const close = () => {
    setSecret(null);
    setProblem(null);
    setGrace(86400);
    roll.reset();
    onClose();
  };

  const submit = async () => {
    if (!apiKey) {
      return;
    }
    setProblem(null);
    try {
      const rolled = await roll.mutateAsync(apiKey);
      await client.invalidateQueries({ queryKey: apiKeysKey(project) });
      setSecret(rolled.secret ?? "");
      announce("API key rolled.");
    } catch (error) {
      setProblem(problemOf(error));
    }
  };

  return (
    <Dialog
      open={apiKey !== null}
      onOpenChange={(open) => {
        if (!open && secret === null && !roll.isPending) {
          close();
        }
      }}
    >
      <DialogContent
        showCloseButton={secret === null}
        onEscapeKeyDown={(event) => secret !== null && event.preventDefault()}
        onInteractOutside={(event) => secret !== null && event.preventDefault()}
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <DialogHeader>
          <DialogTitle>
            {secret === null
              ? `Roll ${apiKey?.name ?? "key"}?`
              : "Your new API key"}
          </DialogTitle>
          <DialogDescription>
            {secret === null
              ? "A new key with the same name and scopes replaces this one. The old key keeps working until the grace period ends, so you can deploy the new one first."
              : "Copy the key now and deploy it. The old key stops working when its grace period ends."}
          </DialogDescription>
        </DialogHeader>
        {secret !== null ? (
          <>
            <ApiKeySecret secret={secret} />
            <DialogFooter>
              <Button type="button" onClick={close}>
                Done
              </Button>
            </DialogFooter>
          </>
        ) : (
          <>
            <fieldset className="flex flex-col gap-2">
              <legend className="text-small font-medium text-ink">
                The old key keeps working for
              </legend>
              {graceChoices.map((choice) => (
                <label
                  key={choice.seconds}
                  className="flex items-center gap-2 text-small text-ink"
                >
                  <input
                    type="radio"
                    name={`${id}-grace`}
                    value={choice.seconds}
                    checked={grace === choice.seconds}
                    onChange={() => setGrace(choice.seconds)}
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
                onClick={close}
                disabled={roll.isPending}
              >
                Cancel
              </Button>
              <Button
                type="button"
                onClick={() => void submit()}
                disabled={roll.isPending}
              >
                {roll.isPending && (
                  <Loader2 aria-hidden="true" className="animate-spin" />
                )}
                Roll key
              </Button>
            </DialogFooter>
          </>
        )}
      </DialogContent>
    </Dialog>
  );
}
