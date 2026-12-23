import { announce } from "@/palette/store";
import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState } from "react";
import { Controller, useForm, useWatch } from "react-hook-form";
import { z } from "zod";
import type { InvitationCreated } from "@orvano/management";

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
import {
  Field,
  FieldDescription,
  FieldGroup,
  FieldLabel,
} from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import type { MemberRole } from "@/auth/roles";

import { EmailLinkCheckbox, useCanEmail } from "./email-link-checkbox";
import { InviteLink } from "./invite-link";
import { invitationsKey, invite, roleDescriptions } from "./invitations";
import { roleLabels } from "./members";

const roles: MemberRole[] = ["admin", "developer", "viewer"];

// The server's rules, so most mistakes show before a request (spec 0010, "Email rule").
const inviteSchema = z.object({
  email: z
    .string()
    .trim()
    .min(3, "Enter an email.")
    .max(254, "Use at most 254 characters.")
    .refine(
      (v) =>
        v.split("@").length === 2 && !v.startsWith("@") && !v.endsWith("@"),
      "Enter an email with one @, such as you@example.com.",
    )
    .refine((v) => !/\s/.test(v), "An email has no spaces."),
  role: z.enum(["admin", "developer", "viewer"]),
  sendEmail: z.boolean(),
});

type InviteValues = z.infer<typeof inviteSchema>;

const serverFields = { email: "email", role: "role" } as const;

/**
 * "Invite member" (spec 0011, "Invite dialog"): an email, a role and "Email the link to them" (spec 0024), then the
 * link shown once in the same dialog with whether it was emailed.
 * Opened with `shown`, it shows a link made elsewhere ("Copy new link").
 */
export function InviteDialog({
  open,
  onOpenChange,
  shown,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  shown?: InvitationCreated | null;
}) {
  const id = useId();
  const client = useQueryClient();
  const [created, setCreated] = useState<InvitationCreated | null>(null);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<InviteValues>({
    resolver: zodResolver(inviteSchema),
    defaultValues: { email: "", role: "developer", sendEmail: true },
  });
  const { errors, isSubmitting } = form.formState;
  const result = shown ?? created;
  const role = useWatch({ control: form.control, name: "role" });
  const canEmail = useCanEmail();

  const change = (next: boolean) => {
    // Escape or an outside click while the link is being made would drop the answer, and the link is shown once.
    if (!next && isSubmitting) {
      return;
    }
    if (!next) {
      form.reset();
      setCreated(null);
      setMessage(null);
    }
    onOpenChange(next);
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const next = await invite(
        values.email.trim(),
        values.role,
        canEmail && values.sendEmail,
      );
      setCreated(next);
      announce(`Invite link made for ${next.email}.`);
      void client.invalidateQueries({ queryKey: invitationsKey });
    } catch (error) {
      setMessage(
        applyProblem(form, error, serverFields, (problem) =>
          problem.code === "invitation.email_taken"
            ? { title: "Already a member", body: problem.hint }
            : null,
        ),
      );
    }
  });

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>
            {result ? "Share the invite link" : "Invite member"}
          </DialogTitle>
          <DialogDescription>
            {result
              ? "Send this link to the person you invited. They set their own name and password."
              : "Choose their email and role. We can email them the link, and you get it to share too."}
          </DialogDescription>
        </DialogHeader>
        {result ? (
          <>
            <InviteLink invitation={result} />
            <DialogFooter>
              <Button onClick={() => change(false)}>Done</Button>
            </DialogFooter>
          </>
        ) : (
          <form noValidate onSubmit={submit} className="flex flex-col gap-4">
            <FieldGroup>
              <TextField
                label="Email"
                error={errors.email}
                errorId={`${id}-email-error`}
              >
                <Input
                  id={`${id}-email`}
                  aria-invalid={errors.email ? true : undefined}
                  aria-describedby={`${id}-email-error`}
                  {...form.register("email")}
                  type="email"
                  autoComplete="off"
                  spellCheck={false}
                  aria-required="true"
                />
              </TextField>
              <Field>
                <FieldLabel htmlFor={`${id}-role`}>Role</FieldLabel>
                <Controller
                  control={form.control}
                  name="role"
                  render={({ field }) => (
                    <Select value={field.value} onValueChange={field.onChange}>
                      <SelectTrigger
                        id={`${id}-role`}
                        aria-describedby={`${id}-role-help`}
                        className="w-full"
                      >
                        <SelectValue />
                      </SelectTrigger>
                      <SelectContent>
                        {roles.map((r) => (
                          <SelectItem key={r} value={r}>
                            {roleLabels[r]}
                          </SelectItem>
                        ))}
                      </SelectContent>
                    </Select>
                  )}
                />
                <FieldDescription id={`${id}-role-help`}>
                  {roleDescriptions[role]}
                </FieldDescription>
              </Field>
              <Controller
                control={form.control}
                name="sendEmail"
                render={({ field }) => (
                  <EmailLinkCheckbox
                    checked={field.value}
                    onCheckedChange={field.onChange}
                    canEmail={canEmail}
                  />
                )}
              />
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
                Create link
              </Button>
            </DialogFooter>
          </form>
        )}
      </DialogContent>
    </Dialog>
  );
}
