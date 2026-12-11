import { maxDrop, type UploadPick } from "./queue";

/** A walk that found more than `maxDrop` files: the drop is refused whole (spec 0052, AC-14). */
export class TooManyFiles extends Error {
  constructor() {
    super(
      `That drop holds more than ${maxDrop.toLocaleString("en")} files. Drop fewer at a time, or upload them with the SDK or the CLI.`,
    );
  }
}

/** The entries to walk, read at once: `webkitGetAsEntry` works only while the drop event runs. */
export function entriesOf(transfer: DataTransfer): FileSystemEntry[] | null {
  const items = Array.from(transfer.items).filter((i) => i.kind === "file");
  if (items.length === 0 || typeof items[0].webkitGetAsEntry !== "function") {
    return null;
  }
  const entries: FileSystemEntry[] = [];
  for (const item of items) {
    const entry = item.webkitGetAsEntry();
    if (!entry) {
      // Not every item is an entry (a file made by a script): read the plain file list instead.
      return null;
    }
    entries.push(entry);
  }
  return entries;
}

function fileOf(entry: FileSystemFileEntry) {
  return new Promise<File>((resolve, reject) => entry.file(resolve, reject));
}

function batchOf(reader: FileSystemDirectoryReader) {
  return new Promise<FileSystemEntry[]>((resolve, reject) =>
    reader.readEntries(resolve, reject),
  );
}

/**
 * Walks the dropped files and folders, keeping each file's path relative to the drop (AC-14). `readEntries` is
 * called until it answers an empty batch, and the walk stops as soon as it passes `maxDrop`.
 */
export async function walk(
  entries: readonly FileSystemEntry[],
  folder: string,
): Promise<UploadPick[]> {
  const picks: UploadPick[] = [];
  const visit = async (entry: FileSystemEntry, path: string) => {
    if (entry.isFile) {
      if (picks.length >= maxDrop) {
        throw new TooManyFiles();
      }
      picks.push({
        file: await fileOf(entry as FileSystemFileEntry),
        name: `${folder}${path}${entry.name}`,
      });
      return;
    }
    if (!entry.isDirectory) {
      return;
    }
    const reader = (entry as FileSystemDirectoryEntry).createReader();
    for (;;) {
      const batch = await batchOf(reader);
      if (batch.length === 0) {
        break;
      }
      for (const child of batch) {
        await visit(child, `${path}${entry.name}/`);
      }
    }
  };
  for (const entry of entries) {
    await visit(entry, "");
  }
  return picks;
}

/** Plain files (a picker, or a browser without the entry API), stored as the folder plus their names. */
export function picksOf(
  list: FileList | readonly File[],
  folder: string,
): UploadPick[] {
  const all = Array.from(list);
  if (all.length > maxDrop) {
    throw new TooManyFiles();
  }
  return all.map((file) => ({ file, name: `${folder}${file.name}` }));
}
