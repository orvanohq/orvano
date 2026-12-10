using Orvano.Wire.Errors;

namespace Orvano.Modules.Storage;

/// <summary>The Storage module's error codes (spec 0041, "API surface").</summary>
internal static class StorageErrors
{
    private const string Docs = "/docs/storage/buckets-files/";

    private const string PermissionsDocs = "/docs/storage/permissions/";

    public static readonly ErrorDefinition BucketNotFound = new("storage.bucket_not_found", 404, "Bucket not found",
        "The project has no bucket with this name, or its rules let you do nothing with its files. A bucket with no rules is open only to server keys, project members and agents with admin.",
        "List the project's buckets. A bucket name is lowercase letters, digits, _ and -.",
        Docs);

    public static readonly ErrorDefinition BucketExists = new("storage.bucket_exists", 409, "Bucket name taken",
        "The project already has a bucket with this name. Bucket names are unique in a project and never change.",
        "Pick another name, or use the existing bucket.",
        Docs);

    public static readonly ErrorDefinition BucketLimitReached = new("storage.bucket_limit_reached", 409, "Too many buckets",
        "The project already holds the most buckets this instance allows (Storage:MaxBucketsPerProject).",
        "Delete a bucket you no longer use. A project holds at most 100 buckets unless the instance allows more.",
        Docs);

    public static readonly ErrorDefinition FileNotFound = new("storage.file_not_found", 404, "File not found",
        "The bucket has no file with this ID that you may read. It may be in another bucket, deleted, or another user's. A file link answers this for every refusal but expiry.",
        "List the bucket's files. A file ID starts with fil_. For a link, sign a new one or check the bucket is public.",
        Docs);

    public static readonly ErrorDefinition FileTooLarge = new("storage.file_too_large", 413, "File too large",
        "The file is over the limit for one upload: the smaller of the bucket's max_file_size and the instance's Storage:MaxUploadSize.",
        "Send a smaller file, or raise the bucket's max_file_size.",
        Docs);

    public static readonly ErrorDefinition MimeTypeNotAllowed = new("storage.mime_type_not_allowed", 415, "File type not allowed",
        "The bucket's allowed_mime_types does not include the file's type. Orvano reads the type from the file's first bytes when it knows them, else from the Content-Type of the file part.",
        "Upload a file of an allowed type, or add its type to the bucket's allowed_mime_types.",
        Docs);

    public static readonly ErrorDefinition UploadInvalid = new("storage.upload_invalid", 400, "Upload not readable",
        "An upload is a multipart/form-data body with exactly one part named file and optional text parts name, metadata and owner_id, at most 4 parts. A replace takes only the file part. An Idempotency-Key needs a Content-Length.",
        "Send the file as a form part named file, as FormData or curl -F file=@path do.",
        Docs);

    public static readonly ErrorDefinition Unavailable = new("storage.unavailable", 503, "Storage unavailable",
        "Orvano could not read or write the file's bytes: the storage folder may be full, read only or missing. Nothing was changed.",
        "Try again later. An operator should check the free space and permissions of Storage:RootPath.",
        Docs);

    public static readonly ErrorDefinition PermissionDenied = new("storage.permission_denied", 403, "The bucket's rules do not allow this",
        "The bucket's permission rules do not let you make this change, for example deleting a file you may read but not delete, uploading a file owned by another user, or listing a bucket whose rules never let you read.",
        "Sign in as a user the rules allow, or change the bucket's rules.",
        PermissionsDocs);

    public static readonly ErrorDefinition UrlExpired = new("storage.url_expired", 403, "Link expired",
        "The signed file link is past the time in its expires parameter.",
        "Ask your app for a new link (file.sign_url). A link lasts at most Storage:SignedUrls:MaxLifetime.",
        PermissionsDocs);

    /// <summary>Every code the module registers.</summary>
    public static IReadOnlyList<ErrorDefinition> All { get; } =
        [BucketNotFound, BucketExists, BucketLimitReached, FileNotFound, FileTooLarge, MimeTypeNotAllowed, UploadInvalid, Unavailable, PermissionDenied, UrlExpired];
}
