import { useQueryClient } from "@tanstack/react-query";
import { Loader2, RefreshCw } from "lucide-react";
import { OrvanoApiError } from "orvano";
import { useId, useRef, useState } from "react";

import type { Domain } from "@orvano/management";

import { CopyButton } from "@/components/copy-button";
import { LoadError } from "@/components/states/load-error";
import { Loading } from "@/components/states/loading";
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
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
} from "@/components/ui/sheet";
import { When } from "@/components/when";
import { ProblemAlert } from "@/functions/problem-alert";
import { isStale } from "@/functions/problems";
import { ConfirmDialog } from "@/members/confirm-dialog";

import { StatusLine } from "../parts";
import {
  checkResultText,
  deleteDomain,
  domainsKey,
  targetText,
  updateDomain,
  useDomain,
  verifyDomain,
} from "../sites";
import { DomainStatus } from "./domain-words";
import {
  choiceOf,
  requestOf,
  TargetFields,
  type TargetChoice,
} from "./target-fields";

/**
 * A domain's detail (spec 0090, AC-12): the TXT record to add, the routing records, the checks and, for developers and
 * up, Verify now, Change target and Remove. `domain` is `null` while the sheet is closed; a name the list no longer
 * holds shows the not found state.
 */
export function DomainSheet({
  project,
  name,
  canChange,
  onClose,
  onRemoved,
  onCloseAutoFocus,
}: {
  project: string;
  name: string | null;
  canChange: boolean;
  onClose: () => void;
  onRemoved: (domain: string) => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const query = useDomain(project, name);
  const domain = query.data ?? null;
  const notFound =
    query.error instanceof OrvanoApiError && query.error.status === 404;
  return (
    <Sheet open={name !== null} onOpenChange={(next) => !next && onClose()}>
      <SheetContent
        side="right"
        className="w-full sm:max-w-2xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <SheetHeader className="border-b border-border pr-12">
          <SheetTitle className="font-mono break-all">
            {notFound ? "Domain not found" : (domain?.domain ?? name ?? "")}
          </SheetTitle>
          <SheetDescription>
            {notFound
              ? `This project has no domain ${name ?? ""}. It may have been removed.`
              : "The DNS records this domain needs, and its checks."}
          </SheetDescription>
        </SheetHeader>
        {query.isPending && name !== null && (
          <Loading thing="the domain" className="px-4 pt-4" />
        )}
        {query.isError && !notFound && (
          <div className="px-4 pt-4">
            <LoadError error={query.error} retry={() => void query.refetch()} />
          </div>
        )}
        {domain && (
          <DomainDetail
            key={domain.id}
            project={project}
            domain={domain}
            canChange={canChange}
            onRemoved={onRemoved}
          />
        )}
      </SheetContent>
    </Sheet>
  );
}

function DomainDetail({
  project,
  domain,
  canChange,
  onRemoved,
}: {
  project: string;
  domain: Domain;
  canChange: boolean;
  onRemoved: (domain: string) => void;
}) {
  const client = useQueryClient();
  const [status, setStatus] = useState("");
  const [error, setError] = useState<unknown>(null);
  const [verifying, setVerifying] = useState(false);
  const [changing, setChanging] = useState(false);
  const [removing, setRemoving] = useState(false);
  const changeButton = useRef<HTMLButtonElement>(null);
  const removeButton = useRef<HTMLButtonElement>(null);
  const v = domain.verification;

  const refresh = () =>
    client.invalidateQueries({ queryKey: domainsKey(project) });

  const verify = async () => {
    setVerifying(true);
    setError(null);
    setStatus("");
    try {
      const next = await verifyDomain(project, domain.domain);
      setStatus(
        next.status === "verified"
          ? `${next.domain} is verified.`
          : `Checked: ${checkResultText(next.verification.result ?? "")}.`,
      );
      await refresh();
    } catch (failure) {
      setError(failure);
      if (isStale(failure)) {
        await refresh();
      }
    } finally {
      setVerifying(false);
    }
  };

  return (
    <div className="flex flex-col gap-6 overflow-y-auto px-4 pb-6">
      <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 pt-4 text-small">
        <dt className="text-ink-muted">Status</dt>
        <dd>
          <DomainStatus domain={domain} />
        </dd>
        <dt className="text-ink-muted">Serving</dt>
        <dd className="text-ink">
          {domain.active ? "Serving" : "Not serving"}
        </dd>
        <dt className="text-ink-muted">Target</dt>
        <dd className="text-ink">{targetText(domain.target)}</dd>
        <dt className="text-ink-muted">Last check</dt>
        <dd className="text-ink">
          {v.checked_at ? (
            <>
              <When value={v.checked_at} />
              {v.result && `: ${checkResultText(v.result)}`}
            </>
          ) : (
            "Not checked yet"
          )}
        </dd>
        <dt className="text-ink-muted">Next check</dt>
        <dd className="text-ink">
          <When value={v.next_check_at} fallback="None planned" />
        </dd>
      </dl>

      <section aria-labelledby="txt-heading" className="flex flex-col gap-2">
        <h3 id="txt-heading" className="text-body-strong text-ink">
          Verification record
        </h3>
        <p className="text-small text-ink-muted">
          Add this record at your DNS provider. It proves the domain is yours;
          keep it there, since Orvano checks it again.
        </p>
        <RecordTable
          label="Verification record"
          records={[
            {
              type: v.record_type,
              name: v.record_name,
              value: v.record_value,
            },
          ]}
        />
      </section>

      <section
        aria-labelledby="routing-heading"
        className="flex flex-col gap-2"
      >
        <h3 id="routing-heading" className="text-body-strong text-ink">
          Routing records
        </h3>
        {domain.routing.length === 0 ? (
          <p className="text-small text-ink-muted">
            This instance names no routing target. Point the domain at this
            Orvano server as its operator says.
          </p>
        ) : (
          <>
            <p className="text-small text-ink-muted">
              Point the domain at Orvano with one of these records.
            </p>
            <RecordTable
              label="Routing records"
              records={domain.routing.map((r) => ({
                type: r.record_type,
                name: domain.domain,
                value: r.record_value,
              }))}
            />
          </>
        )}
      </section>

      <StatusLine text={status} />
      <ProblemAlert error={error} />
      {canChange && (
        <div className="flex flex-wrap gap-2">
          <Button disabled={verifying} onClick={() => void verify()}>
            {verifying ? (
              <Loader2 aria-hidden="true" className="animate-spin" />
            ) : (
              <RefreshCw aria-hidden="true" data-icon="inline-start" />
            )}
            Verify now
          </Button>
          <Button
            ref={changeButton}
            variant="secondary"
            onClick={() => setChanging(true)}
          >
            Change target
          </Button>
          <Button
            ref={removeButton}
            variant="ghost"
            onClick={() => setRemoving(true)}
          >
            Remove
          </Button>
        </div>
      )}
      {canChange && (
        <ChangeTargetDialog
          project={project}
          domain={domain}
          open={changing}
          onOpenChange={setChanging}
          onSaved={(text) => {
            setStatus(text);
            setError(null);
          }}
          onCloseAutoFocus={() => changeButton.current?.focus()}
        />
      )}
      <ConfirmDialog
        open={removing}
        onOpenChange={setRemoving}
        title={`Remove ${domain.domain}?`}
        description={
          domain.status === "verified"
            ? `${domain.domain} stops serving at once and its certificate is no longer renewed. You can add it again later.`
            : `${domain.domain} is removed from this project. You can add it again later.`
        }
        action="Remove domain"
        destructive
        onConfirm={async () => {
          setError(null);
          try {
            await deleteDomain(project, domain.domain);
            onRemoved(domain.domain);
            void refresh();
          } catch (failure) {
            setError(failure);
            if (
              failure instanceof OrvanoApiError &&
              (failure.status === 404 || isStale(failure))
            ) {
              await refresh();
            }
          }
        }}
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (removeButton.current?.isConnected) {
            removeButton.current.focus();
          }
        }}
      />
    </div>
  );
}

function RecordTable({
  label,
  records,
}: {
  label: string;
  records: { type: string; name: string; value: string }[];
}) {
  return (
    <ul aria-label={label} className="flex flex-col gap-3">
      {records.map((record, index) => (
        <li
          key={`${record.type}-${record.value}-${index}`}
          className="rounded-md border border-border p-3 text-small"
        >
          <dl className="grid grid-cols-[5rem_1fr] items-center gap-x-3 gap-y-1">
            <dt className="text-ink-muted">Type</dt>
            <dd className="font-mono text-mono-small text-ink">
              {record.type}
            </dd>
            <dt className="text-ink-muted">Name</dt>
            <dd className="flex items-center justify-between gap-2">
              <span className="font-mono text-mono-small break-all text-ink">
                {record.name}
              </span>
              <CopyButton
                value={record.name}
                label={`Copy the ${record.type} record's name`}
              />
            </dd>
            <dt className="text-ink-muted">Value</dt>
            <dd className="flex items-center justify-between gap-2">
              <span className="font-mono text-mono-small break-all text-ink">
                {record.value}
              </span>
              <CopyButton
                value={record.value}
                label={`Copy the ${record.type} record's value`}
              />
            </dd>
          </dl>
        </li>
      ))}
    </ul>
  );
}

/** Change target (spec 0090, AC-12): `domain.update` with the target fields, `null` to detach. */
function ChangeTargetDialog({
  project,
  domain,
  open,
  onOpenChange,
  onSaved,
  onCloseAutoFocus,
}: {
  project: string;
  domain: Domain;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  onSaved: (text: string) => void;
  onCloseAutoFocus: () => void;
}) {
  const id = useId();
  const client = useQueryClient();
  const [target, setTarget] = useState<TargetChoice>(() =>
    choiceOf(domain.target),
  );
  const [targetError, setTargetError] = useState<string | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  const change = (next: boolean) => {
    if (!next && busy) {
      return;
    }
    if (!next) {
      setTarget(choiceOf(domain.target));
      setTargetError(null);
      setProblem(null);
    }
    onOpenChange(next);
  };

  const submit = async () => {
    setProblem(null);
    setTargetError(null);
    const chosen = requestOf(target);
    if ("error" in chosen) {
      setTargetError(chosen.error);
      return;
    }
    setBusy(true);
    try {
      const next = await updateDomain(project, domain.domain, {
        target: chosen.target,
      });
      await client.invalidateQueries({ queryKey: domainsKey(project) });
      onSaved(`${next.domain} now points at: ${targetText(next.target)}.`);
      onOpenChange(false);
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "domain.target_not_found"
      ) {
        setTargetError(error.detail);
      } else {
        setProblem(error);
      }
      if (isStale(error)) {
        void client.invalidateQueries({ queryKey: domainsKey(project) });
      }
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          onCloseAutoFocus();
        }}
      >
        <DialogHeader>
          <DialogTitle>Change target</DialogTitle>
          <DialogDescription>
            What {domain.domain} serves. None detaches it; it keeps its
            verification.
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
              Save target
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
