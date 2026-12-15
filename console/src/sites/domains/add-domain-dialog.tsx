import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { OrvanoApiError } from "orvano";
import { useId, useRef, useState, type RefObject } from "react";

import type { Domain } from "@orvano/management";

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
  Field,
  FieldDescription,
  FieldError,
  FieldLabel,
} from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { ProblemAlert } from "@/functions/problem-alert";

import { createDomain, domainsKey } from "../sites";
import {
  noTarget,
  requestOf,
  TargetFields,
  type TargetChoice,
} from "./target-fields";

/** The problems that belong on the domain field. */
const domainCodes = new Set([
  "domain.invalid",
  "domain.reserved",
  "domain.already_added",
]);

/** The problems that belong on the target. */
const targetCodes = new Set(["domain.target_not_found"]);

/**
 * Add domain (spec 0090, AC-11, AC-12): the name and a target (none, a site with an optional pinned deployment, or a
 * function). `site` presets the target to that site (the site's Settings tab). A success hands the new domain to
 * `onAdded`.
 */
export function AddDomainDialog({
  project,
  site,
  open,
  onOpenChange,
  opener,
  onAdded,
}: {
  project: string;
  site?: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
  onAdded: (domain: Domain) => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const preset: TargetChoice = site
    ? { ...noTarget, kind: "site", site }
    : noTarget;
  const [name, setName] = useState("");
  const [target, setTarget] = useState<TargetChoice>(preset);
  const [nameError, setNameError] = useState<string | null>(null);
  const [targetError, setTargetError] = useState<string | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [added, setAdded] = useState(false);
  const input = useRef<HTMLInputElement>(null);

  const reset = () => {
    setName("");
    setTarget(preset);
    setNameError(null);
    setTargetError(null);
    setProblem(null);
  };

  const change = (next: boolean) => {
    if (!next && busy) {
      return;
    }
    if (!next) {
      reset();
    }
    onOpenChange(next);
  };

  const submit = async () => {
    setProblem(null);
    setNameError(null);
    setTargetError(null);
    const domain = name.trim().toLowerCase();
    if (!domain) {
      setNameError("Enter a domain, such as www.example.com.");
      input.current?.focus();
      return;
    }
    const chosen = requestOf(target);
    if ("error" in chosen) {
      setTargetError(chosen.error);
      return;
    }
    setBusy(true);
    try {
      const answer = await createDomain(
        project,
        chosen.target ? { domain, target: chosen.target } : { domain },
      );
      await client.invalidateQueries({ queryKey: domainsKey(project) });
      reset();
      setAdded(true);
      onOpenChange(false);
      onAdded(answer);
    } catch (error) {
      if (error instanceof OrvanoApiError) {
        if (domainCodes.has(error.code)) {
          setNameError(error.detail);
          input.current?.focus();
          return;
        }
        if (targetCodes.has(error.code)) {
          setTargetError(error.detail);
          return;
        }
        const onDomain = error.errors.find((e) => e.field === "domain");
        if (error.code === "request.validation_failed" && onDomain) {
          setNameError(onDomain.detail);
          input.current?.focus();
          return;
        }
      }
      setProblem(error);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (added) {
            setAdded(false);
            return;
          }
          opener.current?.focus();
        }}
      >
        <DialogHeader>
          <DialogTitle>Add domain</DialogTitle>
          <DialogDescription>
            Serve a site or a function on a domain you own. Orvano shows the DNS
            records to add, then checks them.
          </DialogDescription>
        </DialogHeader>
        <form
          noValidate
          className="flex flex-col gap-4"
          onSubmit={(event) => {
            event.preventDefault();
            void submit();
          }}
        >
          <Field data-invalid={nameError ? true : undefined}>
            <FieldLabel htmlFor={`${id}-domain`}>Domain</FieldLabel>
            <Input
              ref={input}
              id={`${id}-domain`}
              value={name}
              disabled={busy}
              autoComplete="off"
              spellCheck={false}
              placeholder="www.example.com"
              className="font-mono"
              aria-required="true"
              aria-invalid={nameError ? true : undefined}
              aria-describedby={`${id}-domain-help ${id}-domain-error`}
              onChange={(event) => setName(event.target.value)}
            />
            <FieldDescription id={`${id}-domain-help`}>
              A name you control in DNS, without https://.
            </FieldDescription>
            <FieldError id={`${id}-domain-error`}>{nameError}</FieldError>
          </Field>
          <TargetFields
            id={id}
            project={project}
            value={target}
            onChange={(next) => {
              setTarget(next);
              setTargetError(null);
            }}
            error={targetError ?? undefined}
            disabled={busy}
          />
          <ProblemAlert error={problem} />
          <DialogFooter>
            <Button
              type="button"
              variant="secondary"
              disabled={busy}
              onClick={() => change(false)}
            >
              Cancel
            </Button>
            <Button type="submit" disabled={busy}>
              {busy && <Loader2 aria-hidden="true" className="animate-spin" />}
              Add domain
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
