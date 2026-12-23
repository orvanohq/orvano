import { announce } from "@/palette/store";
import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState } from "react";
import { useForm } from "react-hook-form";
import { OrvanoApiError } from "orvano";
import type { RoomRule } from "@orvano/management";

import {
  applyProblem,
  FormAlert,
  type FormMessage,
} from "@/auth/form-problems";
import { TextField } from "@/auth/text-field";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { FieldGroup } from "@/components/ui/field";
import { Input } from "@/components/ui/input";

import {
  createRoomRule,
  principalsOf,
  roomRuleSchema,
  roomRulesKey,
  updateRoomRule,
  valuesOf,
  type RoomRuleValues,
} from "./room-rules";

const serverFields = {
  prefix: "prefix",
  join: "join",
  send: "send",
} as const;

const principalsHelp =
  "Separated by commas: any, guests, users, owner (the user whose ID is part of the room), user:usr_… or label:<label>. Leave it empty to allow nobody.";

/**
 * "Add room rule" and "Edit room rule" (spec 0044, AC-16): the prefix (add only; it never changes) and who may join
 * and send. The server checks every principal; its errors show on the field they name (`join[1]` on Join).
 */
export function RoomRuleDialog({
  project,
  open,
  onOpenChange,
  editing,
}: {
  project: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  editing: RoomRule | null;
}) {
  const id = useId();
  const client = useQueryClient();
  const [message, setMessage] = useState<FormMessage | null>(null);
  const defaults = valuesOf(editing);
  const form = useForm<RoomRuleValues>({
    resolver: zodResolver(roomRuleSchema),
    defaultValues: defaults,
  });
  const { errors, isSubmitting } = form.formState;

  const change = (next: boolean) => {
    if (!next && isSubmitting) {
      return;
    }
    if (!next) {
      form.reset(defaults);
      setMessage(null);
    }
    onOpenChange(next);
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    const lists = {
      join: principalsOf(values.join),
      send: principalsOf(values.send),
    };
    try {
      if (editing) {
        await updateRoomRule(project, editing.prefix, lists);
      } else {
        await createRoomRule(project, { prefix: values.prefix, ...lists });
      }
      await client.invalidateQueries({ queryKey: roomRulesKey(project) });
      form.reset(defaults);
      onOpenChange(false);
      announce(
        editing
          ? `The ${editing.prefix} rule is saved.`
          : `The ${values.prefix} rule is added.`,
      );
    } catch (error) {
      if (
        error instanceof OrvanoApiError &&
        error.code === "realtime.room_rule_exists"
      ) {
        form.setError("prefix", {
          type: "server",
          message: "This project already has a rule for this prefix.",
        });
        form.setFocus("prefix");
        return;
      }
      setMessage(applyProblem(form, error, serverFields));
    }
  });

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>
            {editing ? `Edit ${editing.prefix}` : "Add room rule"}
          </DialogTitle>
          <DialogDescription>
            {editing
              ? "Change who may join and who may send in the rooms under this prefix. Live subscriptions that lose a room end at once."
              : "Choose who may join and who may send in the rooms under a prefix. The rule with the longest matching prefix wins."}
          </DialogDescription>
        </DialogHeader>
        <form noValidate onSubmit={submit} className="flex flex-col gap-4">
          <FieldGroup>
            {!editing && (
              <TextField
                label="Prefix"
                error={errors.prefix}
                errorId={`${id}-prefix-error`}
                help={{
                  id: `${id}-prefix-help`,
                  text: "* for every room, or a room such as chat or doc.team1. It covers that room and every room under it, and never changes.",
                }}
              >
                <Input
                  id={`${id}-prefix`}
                  aria-invalid={errors.prefix ? true : undefined}
                  aria-describedby={`${id}-prefix-help ${id}-prefix-error`}
                  aria-required="true"
                  autoComplete="off"
                  spellCheck={false}
                  placeholder="chat"
                  className="font-mono"
                  {...form.register("prefix")}
                />
              </TextField>
            )}
            <TextField
              label="Who may join"
              error={errors.join}
              errorId={`${id}-join-error`}
              help={{ id: `${id}-join-help`, text: principalsHelp }}
            >
              <Input
                id={`${id}-join`}
                aria-invalid={errors.join ? true : undefined}
                aria-describedby={`${id}-join-help ${id}-join-error`}
                autoComplete="off"
                spellCheck={false}
                className="font-mono"
                {...form.register("join")}
              />
            </TextField>
            <TextField
              label="Who may send"
              error={errors.send}
              errorId={`${id}-send-error`}
              help={{
                id: `${id}-send-help`,
                text: "Track presence and broadcast, in the same form. A key or agent also needs realtime.write.",
              }}
            >
              <Input
                id={`${id}-send`}
                aria-invalid={errors.send ? true : undefined}
                aria-describedby={`${id}-send-help ${id}-send-error`}
                autoComplete="off"
                spellCheck={false}
                className="font-mono"
                {...form.register("send")}
              />
            </TextField>
          </FieldGroup>
          <FormAlert message={message} />
          <DialogFooter>
            <Button
              type="button"
              variant="secondary"
              onClick={() => change(false)}
              disabled={isSubmitting}
            >
              Cancel
            </Button>
            <Button type="submit" disabled={isSubmitting}>
              {isSubmitting && (
                <Loader2 aria-hidden="true" className="animate-spin" />
              )}
              {editing ? "Save" : "Add rule"}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
