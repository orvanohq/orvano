import 'dart:convert';
import 'dart:typed_data';

/// A file to upload (spec 0041): its bytes, or a byte stream with its length, plus a file name and a content type.
///
/// Orvano sniffs the bytes and trusts [contentType] only for formats it cannot recognise, and a bucket may refuse a
/// type. An upload made [OrvanoUpload.stream] is sent once and never retried, since a stream can be read only once.
final class OrvanoUpload {
  /// An upload of [bytes], which a failed call may send again.
  OrvanoUpload.bytes(
    List<int> bytes, {
    required this.fileName,
    this.contentType = 'application/octet-stream',
  }) : _bytes = bytes is Uint8List ? bytes : Uint8List.fromList(bytes),
       _stream = null,
       length = bytes.length;

  /// An upload read from [stream], which must hold exactly [length] bytes. It is sent once: a failed call is not
  /// retried.
  OrvanoUpload.stream(
    Stream<List<int>> stream, {
    required this.length,
    required this.fileName,
    this.contentType = 'application/octet-stream',
  }) : _bytes = null,
       _stream = stream {
    if (length < 0) {
      throw ArgumentError.value(length, 'length', 'Must not be negative.');
    }
  }

  final Uint8List? _bytes;
  final Stream<List<int>>? _stream;
  bool _read = false;

  /// The number of bytes.
  final int length;

  /// The file name sent with the part; Orvano takes it as the file's name when no name is given.
  final String fileName;

  /// The declared content type, such as `image/png`.
  final String contentType;

  /// Whether the upload can be sent more than once: true for bytes, false for a stream.
  bool get isReplayable => _bytes != null;

  /// The bytes, as a stream. A stream upload gives its stream once and throws [StateError] after.
  Stream<List<int>> open() {
    final bytes = _bytes;
    if (bytes != null) {
      return Stream<List<int>>.value(bytes);
    }
    if (_read) {
      throw StateError('A stream upload can be sent only once.');
    }
    _read = true;
    return _stream!;
  }
}

/// A `multipart/form-data` body, part by part (spec 0041): an [OrvanoUpload] is a file part, a [String] a text part,
/// and anything else a JSON part. The generated code builds it; the transport encodes it with [encode].
final class OrvanoForm {
  /// A form of [parts], by part name, in order.
  OrvanoForm(this.parts);

  /// The parts, by name.
  final Map<String, Object?> parts;

  /// Whether every file part can be sent more than once.
  bool get isReplayable =>
      parts.values.whereType<OrvanoUpload>().every((u) => u.isReplayable);

  /// The encoded body: its `Content-Type` (with [boundary]), its exact length and its bytes as a stream.
  ({String contentType, int length, Stream<List<int>> body}) encode(
    String boundary,
  ) {
    final chunks = <Object>[];
    var length = 0;
    void text(String value) {
      final bytes = utf8.encode(value);
      chunks.add(bytes);
      length += bytes.length;
    }

    for (final MapEntry(:key, :value) in parts.entries) {
      if (value == null) {
        continue;
      }
      text('--$boundary\r\n');
      final name = _quoted(key);
      if (value is OrvanoUpload) {
        text(
          'Content-Disposition: form-data; name="$name"; '
          '${_fileName(value.fileName)}\r\n',
        );
        text('Content-Type: ${_line(value.contentType)}\r\n\r\n');
        chunks.add(value);
        length += value.length;
      } else if (value is String) {
        text('Content-Disposition: form-data; name="$name"\r\n\r\n');
        text(value);
      } else {
        text('Content-Disposition: form-data; name="$name"\r\n');
        text('Content-Type: application/json\r\n\r\n');
        text(jsonEncode(value));
      }
      text('\r\n');
    }
    text('--$boundary--\r\n');

    Stream<List<int>> body() async* {
      for (final chunk in chunks) {
        if (chunk is OrvanoUpload) {
          yield* chunk.open();
        } else {
          yield chunk as List<int>;
        }
      }
    }

    return (
      contentType: 'multipart/form-data; boundary=$boundary',
      length: length,
      body: body(),
    );
  }

  /// `filename="..."` with printable ASCII, and `filename*` (RFC 5987) as well when the name holds anything else.
  static String _fileName(String name) {
    final ascii = StringBuffer();
    var plain = true;
    for (final unit in name.runes) {
      if (unit >= 0x20 && unit <= 0x7e && unit != 0x22 && unit != 0x5c) {
        ascii.writeCharCode(unit);
      } else {
        ascii.write('_');
        plain = false;
      }
    }
    if (plain) {
      return 'filename="$ascii"';
    }
    final encoded = StringBuffer();
    for (final byte in utf8.encode(name)) {
      final c = String.fromCharCode(byte);
      if (RegExp(r"^[A-Za-z0-9!#$&+\-.^_`|~]$").hasMatch(c)) {
        encoded.write(c);
      } else {
        encoded.write(
          '%${byte.toRadixString(16).toUpperCase().padLeft(2, '0')}',
        );
      }
    }
    return "filename=\"$ascii\"; filename*=UTF-8''$encoded";
  }

  static String _quoted(String value) =>
      _line(value).replaceAll('"', '%22').replaceAll(r'\', '%5C');

  static String _line(String value) => value.replaceAll(RegExp('[\r\n]'), '');
}
