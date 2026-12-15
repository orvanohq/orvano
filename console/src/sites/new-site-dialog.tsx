import { zodResolver } from "@hookform/resolvers/zod";
import { useQueryClient } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { useId, useState, type RefObject } from "react";
import { Controller, useForm } from "react-hook-form";
import { OrvanoApiError } from "orvano";
import { z } from "zod";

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
import { useRouter } from "@/router/navigation";
import { sitesNav } from "@/shell/nav";

import { siteHref } from "./routes";
import { createSite, siteNamePattern, sitesKey } from "./sites";

const schema = z.object({
  name: z
    .string()
    .trim()
    .min(1, "Enter a name.")
    .max(30, "Use at most 30 characters.")
    .regex(
      siteNamePattern,
      "Use lowercase letters, digits and -, starting and ending with a letter or digit.",
    )
    .refine((name) => !name.includes("--"), "Do not use -- in a name."),
  framework: z.enum(["static", "nextjs"]),
});

type Values = z.infer<typeof schema>;

const empty: Values = { name: "", framework: "static" };

/** The server's answers that belong on the name field (AC-2). */
const nameCodes: Readonly<Record<string, string>> = {
  "site.name_taken": "This project already has a site with this name.",
  "site.name_reserved": "This name is reserved. Choose another.",
};

/**
 * New site (spec 0090, AC-2): a name checked as typed and a framework. On success the dialog closes, the list reads
 * again and the new site's Deployments tab opens.
 */
export function NewSiteDialog({
  project,
  open,
  onOpenChange,
  opener,
}: {
  project: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  opener: RefObject<HTMLElement | null>;
}) {
  const id = useId();
  const client = useQueryClient();
  const router = useRouter();
  const [navigated, setNavigated] = useState(false);
  const [message, setMessage] = useState<FormMessage | null>(null);
  const form = useForm<Values>({
    resolver: zodResolver(schema),
    defaultValues: empty,
    mode: "onChange",
  });
  const { errors, isSubmitting } = form.formState;

  const change = (next: boolean) => {
    if (!next && isSubmitting) {
      return;
    }
    if (!next) {
      form.reset(empty);
      setMessage(null);
    }
    onOpenChange(next);
  };

  const submit = form.handleSubmit(async (values) => {
    setMessage(null);
    try {
      const site = await createSite(project, {
        name: values.name,
        framework: values.framework,
      });
      await client.invalidateQueries({ queryKey: sitesKey(project) });
      form.reset(empty);
      setNavigated(true);
      onOpenChange(false);
      router.push(siteHref(sitesNav.deployments.route, project, site.name));
    } catch (error) {
      const onName =
        error instanceof OrvanoApiError ? nameCodes[error.code] : undefined;
      if (onName) {
        form.setError("name", { type: "server", message: onName });
        form.setFocus("name");
        return;
      }
      setMessage(
        applyProblem(form, error, { name: "name", framework: "framework" }),
      );
    }
  });

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent
        onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (navigated) {
            setNavigated(false);
            return;
          }
          opener.current?.focus();
        }}
      >
        <DialogHeader>
          <DialogTitle>New site</DialogTitle>
          <DialogDescription>
            A site serves your front end on its own address. It shows nothing
            until you deploy it.
          </DialogDescription>
        </DialogHeader>
        <form noValidate onSubmit={submit} className="flex flex-col gap-4">
          <FieldGroup>
            <TextField
              label="Name"
              error={errors.name}
              errorId={`${id}-name-error`}
              help={{
                id: `${id}-name-help`,
                text: "Lowercase letters, digits and -, at most 30. It is the site's address label and never changes.",
              }}
            >
              <Input
                id={`${id}-name`}
                aria-invalid={errors.name ? true : undefined}
                aria-describedby={`${id}-name-help ${id}-name-error`}
                aria-required="true"
                autoComplete="off"
                spellCheck={false}
                placeholder="marketing"
                className="font-mono"
                {...form.register("name")}
              />
            </TextField>
            <Controller
              control={form.control}
              name="framework"
              render={({ field }) => (
                <Field>
                  <FieldLabel htmlFor={`${id}-framework`}>Framework</FieldLabel>
                  <Select
                    value={field.value}
                    onValueChange={field.onChange}
                    disabled={isSubmitting}
                  >
                    <SelectTrigger
                      id={`${id}-framework`}
                      ref={field.ref}
                      aria-describedby={`${id}-framework-help`}
                    >
                      <SelectValue />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectItem value="static">Static</SelectItem>
                      <SelectItem value="nextjs">Next.js</SelectItem>
                    </SelectContent>
                  </Select>
                  <FieldDescription id={`${id}-framework-help`}>
                    Static serves the files you upload. Next.js builds the
                    app&apos;s source and runs its server.
                  </FieldDescription>
                </Field>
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
              Create site
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
