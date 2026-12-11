import { serviceNav, storageNav } from "@/shell/nav";

/** A bucket page's address (spec 0052, AC-9): the route with `?project=`, `?bucket=` and the Files tab's own state. */
export function bucketHref(
  route: string,
  project: string,
  bucket: string,
  options: { prefix?: string; filter?: string; file?: string } = {},
) {
  const params = new URLSearchParams({ project, bucket });
  if (options.prefix) {
    params.set("prefix", options.prefix);
  }
  if (options.filter) {
    params.set("filter", options.filter);
  }
  if (options.file) {
    params.set("file", options.file);
  }
  return `${route}?${params.toString()}`;
}

/** A folder of a bucket's Files tab. */
export function folderHref(project: string, bucket: string, prefix: string) {
  return bucketHref(storageNav.files.route, project, bucket, { prefix });
}

/** The bucket list (the Storage landing). */
export function storageHref(project: string) {
  return `${serviceNav.storage.route}?${new URLSearchParams({ project }).toString()}`;
}
