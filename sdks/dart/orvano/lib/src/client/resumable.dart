import 'dart:convert';

import '../core/core.dart';
import '../core/upload.dart' show releaseUpload;
import '../generated/client/models.dart';
import '../generated/client/services/file.dart';
import '../generated/client/services/upload.dart';
import 'credentials.dart';
import 'errors.dart';
import 'http_transport.dart';
import 'seams.dart';

/// When `file.upload` sends a file over tus (spec 0045, AC-21).
enum OrvanoResumable {
  /// Over tus when the file is larger than 10 MiB and the caller is not a guest; else in one request.
  auto,

  /// Always over tus.
  always,

  /// Always in one multipart request.
  never,
}

/// Files above this size go over tus in [OrvanoResumable.auto] mode: 10 MiB.
const int resumableThreshold = 10 * 1024 * 1024;

/// The default chunk: 8 MiB.
const int defaultChunkSize = 8 * 1024 * 1024;

const int _minChunkSize = 256 * 1024;
const int _maxChunkSize = 100 * 1024 * 1024;

/// The waits, in seconds, between attempts after a failure; they start over after any progress.
const List<int> resumeWaits = [0, 1, 3, 5, 10, 20];

/// The `file` operations, with an [upload] that sends a file above 10 MiB in chunks over tus and resumes after a
/// dropped connection with no app code (spec 0045, AC-21). [Orvano] and [OrvanoServer] answer it as `file`.
final class ResumableFileService extends FileService {
  /// The service on [transport]; [eligible] says whether the caller may make a resumable upload (a guest may not).
  ResumableFileService(
    HttpTransport super.transport, {
    required Future<bool> Function() eligible,
  }) : _transport = transport,
       _uploads = UploadService(transport),
       _eligible = eligible;

  final HttpTransport _transport;
  final UploadService _uploads;
  final Future<bool> Function() _eligible;

  /// Upload a file (spec 0041, spec 0045). Above 10 MiB, or with [resumable] [OrvanoResumable.always], it goes in
  /// chunks of [chunkSize] bytes (256 KiB to 100 MiB, default 8 MiB) over tus: a dropped connection, a timeout, a
  /// `5xx`, a `409` offset mismatch, a `423` or a `429` asks where the upload stands and goes on from there.
  /// [onProgress] hears the bytes Orvano stored after each chunk; [onUploadCreated] hears the upload's address once,
  /// which you may keep and pass back as [uploadUrl] to continue the same file later (for example after a restart).
  /// Else it is one multipart request, retried with [idempotencyKey] when [file] can be read again.
  @override
  Future<StoredFile> upload(
    String bucket, {
    required OrvanoUpload file,
    String? name,
    Map<String, Object?>? metadata,
    String? ownerId,
    String? idempotencyKey,
    Future<void>? abortTrigger,
    OrvanoResumable resumable = OrvanoResumable.auto,
    int chunkSize = defaultChunkSize,
    void Function(int sent, int total)? onProgress,
    void Function(String uploadUrl)? onUploadCreated,
    String? uploadUrl,
  }) async {
    if (chunkSize < _minChunkSize || chunkSize > _maxChunkSize) {
      throw ArgumentError.value(
        chunkSize,
        'chunkSize',
        'Must be from 256 KiB to 100 MiB.',
      );
    }
    final useTus = switch (resumable) {
      OrvanoResumable.never => false,
      OrvanoResumable.always => true,
      OrvanoResumable.auto =>
        file.length > resumableThreshold && await _eligible(),
    };
    if (!useTus) {
      return super.upload(
        bucket,
        file: file,
        name: name,
        metadata: metadata,
        ownerId: ownerId,
        idempotencyKey: idempotencyKey,
        abortTrigger: abortTrigger,
      );
    }
    final location =
        await ResumableSender(
          transport: _transport,
          seams: seamsOf(_transport),
          timeout: attemptTimeoutOf(_transport),
          uploadsPath: '/v1/storage/${Uri.encodeComponent(bucket)}/uploads',
          prefix: 'upload',
          abortTrigger: abortTrigger,
        ).send(
          file,
          name: name,
          metadata: metadata,
          ownerId: ownerId,
          chunkSize: chunkSize,
          onProgress: onProgress,
          onUploadCreated: onUploadCreated,
          uploadUrl: uploadUrl,
        );
    final uploadId = location.substring(location.lastIndexOf('/') + 1);
    final finished = await _uploads.get(
      bucket,
      uploadId,
      abortTrigger: abortTrigger,
    );
    final stored = finished.file;
    if (stored == null) {
      throw StateError(
        'The upload finished, but its file was deleted before it could be read.',
      );
    }
    return stored;
  }
}

/// The chunk loop of one resumable upload: create (or continue [uploadUrl]), every chunk, and the retry and resume
/// rules (spec 0045, AC-21). Not exported.
final class ResumableSender {
  /// A sender for the uploads under [uploadsPath] (`/v1/storage/<bucket>/uploads`).
  ResumableSender({
    required this.transport,
    required this.seams,
    required this.timeout,
    required this.uploadsPath,
    required this.prefix,
    this.abortTrigger,
  });

  /// The transport whose endpoint, project and credentials the tus requests use.
  final HttpTransport transport;

  /// The waits between attempts.
  final Seams seams;

  /// The client's attempt timeout.
  final Duration timeout;

  /// Where the bucket's uploads live.
  final String uploadsPath;

  /// `upload` or `bucket_upload`, for the operation names.
  final String prefix;

  /// Stops the upload and leaves it on the server until it expires.
  final Future<void>? abortTrigger;

  /// Sends [file] and answers the upload's address once every byte is stored.
  Future<String> send(
    OrvanoUpload file, {
    String? name,
    Map<String, Object?>? metadata,
    String? ownerId,
    required int chunkSize,
    void Function(int sent, int total)? onProgress,
    void Function(String uploadUrl)? onUploadCreated,
    String? uploadUrl,
  }) async {
    try {
      return await _send(
        file,
        name: name,
        metadata: metadata,
        ownerId: ownerId,
        chunkSize: chunkSize,
        onProgress: onProgress,
        onUploadCreated: onUploadCreated,
        uploadUrl: uploadUrl,
      );
    } finally {
      releaseUpload(file);
    }
  }

  /// Waits before the next try after [failure], the [attempt]th in a row (from 0), or throws it when it is not worth
  /// one.
  Future<void> _pause(OrvanoException failure, int attempt) async {
    if (!isResumable(failure) || attempt >= resumeWaits.length) {
      throw failure;
    }
    final retryAfter = failure is OrvanoApiException
        ? failure.retryAfter
        : null;
    if (retryAfter != null && retryAfter > const Duration(seconds: 10)) {
      throw failure;
    }
    final planned = Duration(seconds: resumeWaits[attempt]);
    await seams.delay(
      retryAfter != null && retryAfter > planned ? retryAfter : planned,
    );
  }

  Future<String> _send(
    OrvanoUpload file, {
    String? name,
    Map<String, Object?>? metadata,
    String? ownerId,
    required int chunkSize,
    void Function(int sent, int total)? onProgress,
    void Function(String uploadUrl)? onUploadCreated,
    String? uploadUrl,
  }) async {
    final total = file.length;
    final owner = CallOwner();

    Future<TusAnswer> request(
      String name,
      String method,
      String path, {
      Map<String, String> headers = const {},
      Uint8List? body,
      Duration? within,
    }) => sendTus(
      transport,
      operation: '$prefix.$name',
      method: method,
      path: path,
      headers: headers,
      body: body,
      timeout: within ?? timeout,
      owner: owner,
      abortTrigger: abortTrigger,
    );

    int offsetOf(TusAnswer answer) {
      final offset = int.tryParse(answer.headers['upload-offset'] ?? '');
      if (offset == null || offset < 0 || offset > total) {
        throw OrvanoResponseException(
          status: answer.status,
          requestId: answer.headers['orvano-request-id'],
        );
      }
      return offset;
    }

    bool isFinished(TusAnswer answer, int offset) =>
        answer.headers['orvano-file-id'] != null || offset == total;

    // A chunk may take the client's timeout or its size at 32 KiB per second, whichever is longer; the last one adds
    // the file's size at 50 MiB per second for the finish's hash.
    Duration chunkTimeout(int bytes, bool last) {
      final sending = Duration(
        microseconds: (bytes / (32 * 1024) * 1000000).ceil(),
      );
      final longest = sending > timeout ? sending : timeout;
      return last
          ? longest +
                Duration(
                  microseconds: (total / (50 * 1024 * 1024) * 1000000).ceil(),
                )
          : longest;
    }

    // The first request of an upload has no offset to ask for, so it is simply sent again after the same waits. A
    // create that was stored but not answered leaves an upload that expires unused (AC-16).
    Future<TusAnswer> first(Future<TusAnswer> Function() send) async {
      OrvanoException? failure;
      for (var attempt = 0; ; attempt++) {
        try {
          return await send();
        } on OrvanoAbortedException {
          rethrow;
        } on OrvanoException catch (error) {
          if (owner.changed) {
            throw failure ?? error;
          }
          failure = error;
          await _pause(error, attempt);
        }
      }
    }

    Future<String> create() async {
      final answer = await first(
        () => request(
          'create',
          'POST',
          uploadsPath,
          headers: {
            'Upload-Length': '$total',
            'Upload-Metadata': uploadMetadata({
              'name': name ?? file.fileName,
              'filetype': file.contentType,
              'metadata': metadata == null ? null : jsonEncode(metadata),
              'owner_id': ownerId,
            }),
          },
        ),
      );
      final location = answer.headers['location'];
      if (location == null || !location.startsWith('$uploadsPath/')) {
        throw OrvanoResponseException(
          status: answer.status,
          requestId: answer.headers['orvano-request-id'],
        );
      }
      onUploadCreated?.call(location);
      return location;
    }

    Future<TusAnswer> head(String location) =>
        request('head', 'HEAD', location);

    // Continue an earlier upload only when it is this route set's and bucket's, and HEAD finds it open for this size.
    String? earlier;
    var offset = 0;
    var finished = false;
    if (uploadUrl != null &&
        uploadUrl.startsWith('$uploadsPath/') &&
        RegExp(
          r'^upl_[0-9a-z]+$',
        ).hasMatch(uploadUrl.substring(uploadsPath.length + 1))) {
      try {
        final found = await first(() => head(uploadUrl));
        if (found.headers['upload-length'] == '$total') {
          earlier = uploadUrl;
          offset = offsetOf(found);
          finished = isFinished(found, offset);
        }
      } on OrvanoException catch (error) {
        if (!isGone(error)) {
          rethrow;
        }
      }
    }
    var location = earlier ?? await create();
    if (!finished) {
      onProgress?.call(offset, total);
    }

    var attempt = 0;
    var restarted = false;
    // Where the last chunk ended. A stream cannot be read past it while part of that chunk is still to be sent.
    var sentEnd = 0;
    while (!finished) {
      final next = offset + chunkSize < total ? offset + chunkSize : total;
      final end = !file.canSeek && offset < sentEnd ? sentEnd : next;
      sentEnd = end;
      OrvanoException failure;
      try {
        final bytes = await file.range(offset, end);
        final answer = await request(
          'append',
          'PATCH',
          location,
          headers: {'Upload-Offset': '$offset'},
          body: bytes,
          within: chunkTimeout(end - offset, end == total),
        );
        final reached = offsetOf(answer);
        finished = isFinished(answer, reached);
        if (reached > offset) {
          attempt = 0;
        }
        offset = reached;
        onProgress?.call(offset, total);
        continue;
      } on OrvanoAbortedException {
        rethrow;
      } on OrvanoApiException catch (error) {
        if (error.code == 'storage.upload_finished') {
          break;
        }
        failure = error;
      } on OrvanoException catch (error) {
        failure = error;
      }
      await _pause(failure, attempt);
      attempt++;

      // Ask where the upload stands, and go on from there.
      try {
        final found = await head(location);
        final stands = offsetOf(found);
        if (stands > offset) {
          attempt = 0;
        }
        offset = stands;
        finished = isFinished(found, offset);
      } on OrvanoAbortedException {
        rethrow;
      } on OrvanoException catch (error) {
        if (owner.changed) {
          throw failure;
        }
        if (isGone(error) && !restarted) {
          // Gone (expired, or its bytes were lost): start again from the first byte, once.
          restarted = true;
          location = await create();
          offset = 0;
          continue;
        }
        if (!isResumable(error) || attempt >= resumeWaits.length) {
          rethrow;
        }
      }
    }
    if (offset != total) {
      onProgress?.call(total, total);
    }
    return location;
  }
}

/// Whether a failed tus request is worth asking `HEAD` and going on (spec 0045, AC-20).
bool isResumable(Object error) => switch (error) {
  OrvanoNetworkException() => true,
  OrvanoResponseException(:final status) => status >= 500 && status != 501,
  OrvanoApiException(:final status, :final code) =>
    (status >= 500 && status != 501) ||
        status == 423 ||
        status == 429 ||
        (status == 409 && code == 'storage.upload_offset_mismatch'),
  _ => false,
};

/// Whether the upload is gone: a `404`, with or without a problem body (a `HEAD` has none).
bool isGone(OrvanoException error) => switch (error) {
  OrvanoApiException(:final status) => status == 404,
  OrvanoResponseException(:final status) => status == 404,
  _ => false,
};

/// The `Upload-Metadata` value: each key with its value in base64; a null value is left out.
String uploadMetadata(Map<String, String?> pairs) => [
  for (final MapEntry(:key, :value) in pairs.entries)
    if (value != null) '$key ${base64.encode(utf8.encode(value))}',
].join(',');
