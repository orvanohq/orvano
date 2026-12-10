import 'dart:io';

import 'package:orvano/orvano.dart';

/// Files on the device as uploads (spec 0045, AC-21), on platforms with `dart:io` (iOS and Android).
abstract final class OrvanoUploadFile {
  /// An upload of [file] that reads only the range each chunk needs, so a large file never sits in memory and
  /// `file.upload` resumes it from any offset after a dropped connection. [fileName] defaults to the file's own
  /// name; Orvano sniffs the bytes and trusts [contentType] only for formats it cannot recognise.
  ///
  /// The file must not change while it uploads: its length is read once, here.
  static Future<OrvanoUpload> fromFile(
    File file, {
    String? fileName,
    String contentType = 'application/octet-stream',
  }) async {
    final length = await file.length();
    final name = fileName ?? file.uri.pathSegments.last;
    return OrvanoUpload.ranged(
      length: length,
      fileName: name.isEmpty ? 'file' : name,
      contentType: contentType,
      read: (start, end) => file.openRead(start, end),
    );
  }
}
