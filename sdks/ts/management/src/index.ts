// @orvano/management: the console only (management) operations, for the console. Never published.
import {
  createTusSender,
  withResumableUpload,
  type TransportOptions,
  type WithResumableUpload,
} from "orvano";

import type {
  BucketFileService,
  ManagementServices,
} from "./generated/index.ts";

export * from "./generated/index.ts";

/** The management services with a `bucketFile.upload` that sends a file above 10 MiB over tus (spec 0045, AC-20). */
export type ResumableManagementServices = Omit<
  ManagementServices,
  "bucketFile"
> & {
  readonly bucketFile: WithResumableUpload<BucketFileService>;
};

/**
 * Gives `services.bucketFile.upload` the resumable options of `file.upload`. `options` are the settings of the
 * transport behind `services` (its URL, `fetch`, cookies and credential), which the tus requests reuse.
 */
export function withResumableBucketUpload(
  services: ManagementServices,
  options: TransportOptions,
): ResumableManagementServices {
  const bucketFile = withResumableUpload(services.bucketFile, {
    send: createTusSender(options),
    timeout: options.timeout ?? 30_000,
    routes: "management",
    eligible: () => true,
    get: (bucket, uploadId, call) => {
      if (call.project === undefined) {
        throw new TypeError("bucket_upload.get needs a project.");
      }
      return services.bucketUpload.get(bucket, uploadId, {
        signal: call.signal,
        project: call.project as `prj_${string}`,
      });
    },
  });
  return { ...services, bucketFile };
}
