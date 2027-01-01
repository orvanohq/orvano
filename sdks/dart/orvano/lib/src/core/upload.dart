import 'dart:async';
import 'dart:convert';
import 'dart:typed_data';

/// A file to upload (spec 0041): its bytes, a byte stream with its length, or a source that reads any range (spec
/// 0045), plus a file name and a content type.
///
/// Orvano sniffs the bytes and trusts [contentType] only for formats it cannot recognise, and a bucket may refuse a
/// type. An upload made [OrvanoUpload.stream] is sent once and never retried in one request, since a stream can be
/// read only once; over tus (a file above 10 MiB) it holds one chunk in memory at a time, so it resumes only within the
/// chunk that was cut. Bytes and ranged uploads resume from any offset.
final class OrvanoUpload {
  /// An upload of [bytes], which a failed call may send again.
  OrvanoUpload.bytes(
    List<int> bytes, {
    required this.fileName,
    this.contentType = 'application/octet-stream',
  }) : _bytes = bytes is Uint8List ? bytes : Uint8List.fromList(bytes),
       _stream = null,
       _read = null,
       length = bytes.length;

  /// An upload read from [stream], which must hold exactly [length] bytes. It is sent once: a failed call is not
  /// retried.
  OrvanoUpload.stream(
    Stream<List<int>> stream, {
    required this.length,
    required this.fileName,
    this.contentType = 'application/octet-stream',
  }) : _bytes = null,
       _stream = stream,
       _read = null {
    if (length < 0) {
      throw ArgumentError.value(length, 'length', 'Must not be negative.');
    }
  }

  /// An upload of [length] bytes that [read] gives range by range (spec 0045): `read(start, end)` answers the bytes
  /// from [start] up to, not including, [end], and may be called again for any range, so the upload retries and
  /// resumes from any offset. `orvano_flutter`'s `OrvanoUploadFile.fromFile` builds one on `File.openRead`.
  OrvanoUpload.ranged({
    required this.length,
    required this.fileName,
    this.contentType = 'application/octet-stream',
    required Stream<List<int>> Function(int start, int end) read,
  }) : _bytes = null,
       _stream = null,
       _read = read {
    if (length < 0) {
      throw ArgumentError.value(length, 'length', 'Must not be negative.');
    }
  }

  final Uint8List? _bytes;
  final Stream<List<int>>? _stream;
  final Stream<List<int>> Function(int start, int end)? _read;
  bool _opened = false;

  // A stream upload sent over tus: what is left of the stream, and the chunk it read last.
  StreamIterator<List<int>>? _iterator;
  List<int> _pending = const [];
  int _heldStart = 0;
  Uint8List _held = Uint8List(0);

  /// The number of bytes.
  final int length;

  /// The file name sent with the part; Orvano takes it as the file's name when no name is given.
  final String fileName;

  /// The declared content type, such as `image/png`.
  final String contentType;

  /// Whether the upload can be sent more than once: true for bytes and ranged uploads, false for a stream.
  bool get isReplayable => _stream == null;

  /// Whether any range can be read again: true for bytes and ranged uploads, false for a stream.
  bool get canSeek => _stream == null;

  /// The bytes, as a stream. A stream upload gives its stream once and throws [StateError] after.
  Stream<List<int>> open() {
    final bytes = _bytes;
    if (bytes != null) {
      return Stream<List<int>>.value(bytes);
    }
    final read = _read;
    if (read != null) {
      return read(0, length);
    }
    if (_opened) {
      throw StateError('A stream upload can be sent only once.');
    }
    _opened = true;
    return _stream!;
  }

  /// The bytes from [start] up to, not including, [end] (spec 0045, a tus chunk). Bytes and ranged uploads answer
  /// any range; a stream upload answers the next range in order or a part of the last one it gave, and throws
  /// [StateError] for anything else (it cannot go back further than one chunk).
  Future<Uint8List> range(int start, int end) async {
    if (start < 0 || end < start || end > length) {
      throw RangeError('The range $start to $end is outside 0 to $length.');
    }
    final bytes = _bytes;
    if (bytes != null) {
      return Uint8List.sublistView(bytes, start, end);
    }
    final read = _read;
    if (read != null) {
      final builder = BytesBuilder(copy: false);
      await for (final part in read(start, end)) {
        builder.add(part);
      }
      final answer = builder.takeBytes();
      if (answer.length != end - start) {
        throw StateError(
          'The ranged upload gave ${answer.length} bytes for the range $start to $end.',
        );
      }
      return answer;
    }
    final heldEnd = _heldStart + _held.length;
    if (start >= _heldStart && end <= heldEnd) {
      return Uint8List.sublistView(_held, start - _heldStart, end - _heldStart);
    }
    if (start != heldEnd) {
      throw StateError(
        'A stream upload can resume only within the chunk it sent last; read it again with OrvanoUpload.ranged.',
      );
    }
    if (_iterator == null) {
      if (_opened) {
        throw StateError('A stream upload can be sent only once.');
      }
      _opened = true;
      _iterator = StreamIterator<List<int>>(_stream!);
    }
    final iterator = _iterator!;
    final builder = BytesBuilder(copy: false);
    var count = 0;
    final wanted = end - start;
    if (_pending.isNotEmpty) {
      final take = _pending.length < wanted ? _pending.length : wanted;
      builder.add(_pending.sublist(0, take));
      _pending = _pending.sublist(take);
      count += take;
    }
    while (count < wanted && await iterator.moveNext()) {
      final part = iterator.current;
      final take = part.length < wanted - count ? part.length : wanted - count;
      builder.add(part.sublist(0, take));
      if (take < part.length) {
        _pending = part.sublist(take);
      }
      count += take;
    }
    if (count != wanted) {
      throw StateError(
        'The stream upload ended after ${start + count} of its $length bytes.',
      );
    }
    _heldStart = start;
    _held = builder.takeBytes();
    if (end == length) {
      // Everything was read, and the last chunk stays held for a retry.
      releaseUpload(this);
    }
    return _held;
  }
}

/// Lets go of the source of a stream upload that was read in part over tus, so its producer can finish. Not exported.
void releaseUpload(OrvanoUpload upload) {
  final iterator = upload._iterator;
  if (iterator != null) {
    unawaited(
      Future<void>.sync(iterator.cancel).catchError((Object _) {
        // The upload has its own outcome; a source that fails to close does not change it.
      }),
    );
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
