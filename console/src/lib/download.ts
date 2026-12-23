/**
 * Saves `bytes` or text as a file through a `blob:` URL. Text is UTF-8 with no byte order mark. The URL is revoked a
 * second later: at once cancels the download in some browsers.
 */
export function downloadFile(
  name: string,
  content: string | Uint8Array<ArrayBuffer>,
  type: string,
) {
  const url = URL.createObjectURL(new Blob([content], { type }));
  const link = document.createElement("a");
  link.href = url;
  link.download = name;
  link.click();
  setTimeout(() => URL.revokeObjectURL(url), 1_000);
}
