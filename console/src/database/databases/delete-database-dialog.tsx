import { useQueryClient } from "@tanstack/react-query";
import { OrvanoApiError } from "orvano";
import { useState } from "react";

import type { DatabaseInfo } from "@orvano/management";

import { FormAlert, type FormMessage } from "@/auth/form-problems";
import { TypeToConfirm } from "@/components/type-to-confirm";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";

import { databaseKey } from "../schema";

import { databasesKey, deleteDatabase, isDatabaseNotFound } from "./databases";

/** What goes with a database, in its own words (spec 0094, AC-7 and AC-26): its tables, rules, history and login. */
export function deleteWords(database: DatabaseInfo): string {
  const n = database.table_count;
  const tables =
    n === 0
      ? "It holds no tables yet."
      : n === 1
        ? "Its 1 table and every row in it are deleted."
        : `Its ${n} tables and every row in them are deleted.`;
  return `${tables} Its rules, its migration history and its SQL console login go with it. Files in storage stay in their buckets. This cannot be undone.`;
}

/**
 * Delete database (spec 0094, AC-26): the database's own wording of what goes with it, then its name typed (the API's
 * `confirm`). A database already gone counts as deleted. Afterwards the list is read again; `onDeleted` says where
 * focus goes, since the row that opened the dialog is gone.
 */
export function DeleteDatabaseDialog({
  project,
  database,
  onOpenChange,
  onDeleted,
  onCloseAutoFocus,
}: {
  project: string;
  /** The database to delete, or `null` while the dialog is closed. */
  database: DatabaseInfo | null;
  onOpenChange: (open: boolean) => void;
  onDeleted: (name: string) => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const client = useQueryClient();
  const [deleting, setDeleting] = useState(false);
  const [message, setMessage] = useState<FormMessage | null>(null);
  // The last database shown stays in the dialog while it closes.
  const [shown, setShown] = useState<DatabaseInfo | null>(database);
  if (database !== null && database !== shown) {
    setShown(database);
    setMessage(null);
  }

  const confirm = async (target: DatabaseInfo) => {
    setMessage(null);
    setDeleting(true);
    try {
      await deleteDatabase(project, target.name);
    } catch (error) {
      if (!isDatabaseNotFound(error)) {
        setDeleting(false);
        setMessage(
          error instanceof OrvanoApiError
            ? { title: error.detail, body: error.hint }
            : {
                title: "Could not reach Orvano",
                body: "Check your connection, then try again.",
              },
        );
        return;
      }
    }
    client.removeQueries({ queryKey: databaseKey(project, target.name) });
    await client.invalidateQueries({ queryKey: databasesKey(project) });
    setDeleting(false);
    onDeleted(target.name);
  };

  return (
    <Dialog
      open={database !== null}
      onOpenChange={(next) => !deleting && onOpenChange(next)}
    >
      <DialogContent onCloseAutoFocus={onCloseAutoFocus}>
        {shown && (
          <>
            <DialogHeader>
              <DialogTitle>Delete {shown.name}?</DialogTitle>
              <DialogDescription>{deleteWords(shown)}</DialogDescription>
            </DialogHeader>
            <TypeToConfirm
              resourceName={shown.name}
              actionLabel={deleting ? "Deleting…" : "Delete database"}
              disabled={deleting}
              onConfirm={() => void confirm(shown)}
            >
              <FormAlert message={message} />
            </TypeToConfirm>
          </>
        )}
      </DialogContent>
    </Dialog>
  );
}
