"use client";

import { MoreHorizontal } from "lucide-react";
import Link from "next/link";

import type { StorageEntry } from "@orvano/management";

import { Button } from "@/components/ui/button";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";

import { downloadFile, signProblem } from "./link-actions";

/**
 * A file row's menu (spec 0052, AC-10, AC-13): Open, Download and Copy link for every role; Delete for developers and
 * admins. Copying and problems show through the tab's own live regions.
 */
export function RowMenu({
  project,
  bucket,
  entry,
  href,
  canChange,
  onCopy,
  onProblem,
  onDelete,
}: {
  project: string;
  bucket: string;
  entry: StorageEntry;
  href: string;
  canChange: boolean;
  onCopy: (entry: StorageEntry) => void;
  onProblem: (text: string) => void;
  onDelete: (entry: StorageEntry) => void;
}) {
  const file = entry.file;
  if (!file) {
    return null;
  }
  return (
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <Button
          variant="ghost"
          size="icon-sm"
          aria-label={`Actions for ${entry.name}`}
        >
          <MoreHorizontal aria-hidden="true" />
        </Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end">
        <DropdownMenuItem asChild>
          <Link href={href} scroll={false}>
            Open
          </Link>
        </DropdownMenuItem>
        <DropdownMenuItem
          onSelect={() =>
            void downloadFile(project, bucket, file).catch((error: unknown) =>
              onProblem(signProblem(error)),
            )
          }
        >
          Download
        </DropdownMenuItem>
        <DropdownMenuItem onSelect={() => onCopy(entry)}>
          Copy link for 1 hour
        </DropdownMenuItem>
        {canChange && (
          <>
            <DropdownMenuSeparator />
            <DropdownMenuItem
              variant="destructive"
              onSelect={() => onDelete(entry)}
            >
              Delete
            </DropdownMenuItem>
          </>
        )}
      </DropdownMenuContent>
    </DropdownMenu>
  );
}
