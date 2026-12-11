import { createElement } from "react";
import {
  File,
  FileArchive,
  FileCode,
  FileText,
  Film,
  Folder,
  Image,
  Music,
  type LucideIcon,
} from "lucide-react";

const archives = new Set([
  "application/zip",
  "application/gzip",
  "application/x-gzip",
  "application/x-tar",
  "application/x-7z-compressed",
  "application/vnd.rar",
  "application/x-bzip2",
  "application/zstd",
]);

const code = new Set([
  "application/json",
  "application/xml",
  "application/x-ndjson",
  "application/javascript",
  "text/javascript",
  "text/css",
  "text/html",
  "text/xml",
]);

/** A type's icon (spec 0052, *Console design*): image, film, music, file text, file code, file archive, file. */
export function iconOf(kind: "folder" | "file", mimeType?: string): LucideIcon {
  if (kind === "folder") {
    return Folder;
  }
  const type = mimeType ?? "";
  if (type.startsWith("image/")) {
    return Image;
  }
  if (type.startsWith("video/")) {
    return Film;
  }
  if (type.startsWith("audio/")) {
    return Music;
  }
  if (archives.has(type)) {
    return FileArchive;
  }
  if (code.has(type)) {
    return FileCode;
  }
  if (type.startsWith("text/")) {
    return FileText;
  }
  return File;
}

/** The decorative icon beside a name: the name itself says what the entry is. */
export function TypeIcon({
  kind,
  mimeType,
  className,
}: {
  kind: "folder" | "file";
  mimeType?: string;
  className?: string;
}) {
  return createElement(iconOf(kind, mimeType), {
    "aria-hidden": true,
    strokeWidth: 1.5,
    className,
  });
}
