"use client";

import Link from "next/link";
import { useId } from "react";

import { Checkbox } from "@/components/ui/checkbox";
import {
  Field,
  FieldContent,
  FieldDescription,
  FieldLabel,
} from "@/components/ui/field";
import { useSmtpSettingsQuery } from "@/instance-settings/smtp";
import { instanceSettingsItem } from "@/shell/nav";

/**
 * Whether this instance can email an invite link (spec 0024, AC-17): `false` only when the SMTP read says it is not
 * set up. While it loads, or when the read fails, the box stays on and the server decides through `email_skipped`.
 */
export function useCanEmail(): boolean {
  const smtp = useSmtpSettingsQuery();
  return smtp.data?.configured !== false;
}

/** "Email the link to them": checked by default, unchecked and disabled when email is not set up. */
export function EmailLinkCheckbox({
  checked,
  onCheckedChange,
  canEmail,
}: {
  checked: boolean;
  onCheckedChange: (checked: boolean) => void;
  canEmail: boolean;
}) {
  const id = useId();
  return (
    <Field orientation="horizontal">
      <Checkbox
        id={`${id}-send`}
        checked={canEmail && checked}
        disabled={!canEmail}
        onCheckedChange={(on) => onCheckedChange(on === true)}
        aria-describedby={canEmail ? undefined : `${id}-send-help`}
      />
      <FieldContent>
        <FieldLabel htmlFor={`${id}-send`}>Email the link to them</FieldLabel>
        {!canEmail && (
          <FieldDescription id={`${id}-send-help`}>
            Email isn&apos;t set up on this instance.{" "}
            <Link
              href={instanceSettingsItem.route}
              className="rounded-sm font-medium text-brand-ink underline underline-offset-4 outline-none focus-visible:ring-2 focus-visible:ring-ring"
            >
              Set it up in Instance settings
            </Link>
            .
          </FieldDescription>
        )}
      </FieldContent>
    </Field>
  );
}
