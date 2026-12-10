import 'dart:convert';

import 'package:orvano/orvano.dart';
import 'package:test/test.dart';

import 'support/clients.dart';
import 'support/fake_http.dart';

/// Multipart uploads and binary downloads through the real transport (spec 0041, AC-21).
void main() {
  Map<String, Object?> storedFile() => {
    'id': 'fil_1',
    'bucket': 'avatars',
    'bucket_id': 'bkt_1',
    'name': 'a.png',
    'size': 3,
    'mime_type': 'image/png',
    'sha256': 'abc',
    'owner_id': null,
    'metadata': <String, Object?>{},
    'created_at': '2026-12-06T12:00:00Z',
    'updated_at': '2026-12-06T12:00:00Z',
  };

  String boundaryOf(Sent sent) {
    final type = sent.header('Content-Type')!;
    expect(type, startsWith('multipart/form-data; boundary=orvano-'));
    return type.substring('multipart/form-data; boundary='.length);
  }

  group('upload', () {
    test(
      'sends the parts as multipart with an exact Content-Length and a key',
      () async {
        final http = FakeHttp([json(storedFile(), status: 201)]);

        final file = await client(http).file.upload(
          'avatars',
          file: OrvanoUpload.bytes(
            [1, 2, 255],
            fileName: 'a.png',
            contentType: 'image/png',
          ),
          name: 'avatar',
          metadata: {'size': 'small'},
          idempotencyKey: 'key-1',
        );

        expect(file.id, 'fil_1');
        final sent = http.sent.single;
        expect(sent.method, 'POST');
        expect(sent.url.path, '/v1/storage/avatars/files');
        expect(sent.header('Idempotency-Key'), 'key-1');
        expect(sent.header('Accept'), 'application/json');
        final boundary = boundaryOf(sent);
        final expected = <int>[
          ...utf8.encode(
            '--$boundary\r\n'
            'Content-Disposition: form-data; name="file"; filename="a.png"\r\n'
            'Content-Type: image/png\r\n\r\n',
          ),
          1,
          2,
          255,
          ...utf8.encode(
            '\r\n--$boundary\r\n'
            'Content-Disposition: form-data; name="name"\r\n\r\n'
            'avatar\r\n'
            '--$boundary\r\n'
            'Content-Disposition: form-data; name="metadata"\r\n'
            'Content-Type: application/json\r\n\r\n'
            '{"size":"small"}\r\n'
            '--$boundary--\r\n',
          ),
        ];
        expect(sent.bytes, expected);
        expect(sent.contentLength, expected.length);
      },
    );

    test('a bytes upload is retried with the same bytes and key', () async {
      final world = TestWorld();
      final http = FakeHttp([raw(503), json(storedFile(), status: 201)]);

      await client(http, world: world).file.upload(
        'avatars',
        file: OrvanoUpload.bytes([7, 8], fileName: 'b.bin'),
      );

      expect(http.sent, hasLength(2));
      final [first, second] = http.sent;
      expect(first.header('Idempotency-Key'), second.header('Idempotency-Key'));
      expect(second.bytes.length, first.bytes.length);
      expect(second.contentLength, second.bytes.length);
    });

    test('a stream upload is sent once and never retried', () async {
      final http = FakeHttp([raw(503)]);
      final upload = OrvanoUpload.stream(
        Stream.fromIterable([
          [1, 2],
          [3],
        ]),
        length: 3,
        fileName: 'c.bin',
      );

      await expectLater(
        client(http).file.upload('avatars', file: upload),
        throwsA(isA<OrvanoException>()),
      );

      expect(http.sent, hasLength(1));
      expect(http.sent.single.contentLength, http.sent.single.bytes.length);
      expect(upload.isReplayable, isFalse);
      expect(upload.open, throwsStateError);
    });

    test('a file name that is not plain ASCII also goes as filename*', () {
      final encoded = OrvanoForm({
        'file': OrvanoUpload.bytes([], fileName: 'ré "x".png'),
      }).encode('b');

      return encoded.body.expand((chunk) => chunk).toList().then((bytes) {
        final text = utf8.decode(bytes);
        expect(
          text,
          contains(
            'filename="r_ _x_.png"; filename*=UTF-8\'\'r%C3%A9%20%22x%22.png',
          ),
        );
        expect(bytes, hasLength(encoded.length));
      });
    });

    test('a part that is null is left out', () async {
      final encoded = OrvanoForm({
        'file': OrvanoUpload.bytes([1], fileName: 'a'),
        'name': null,
      }).encode('b');
      final bytes = await encoded.body.expand((chunk) => chunk).toList();

      expect(
        utf8.decode(bytes, allowMalformed: true),
        isNot(contains('name="name"')),
      );
      expect(bytes, hasLength(encoded.length));
    });
  });

  group('download', () {
    test('answers the bytes as a Uint8List whatever their type', () async {
      final http = FakeHttp([
        raw(
          200,
          body: [0, 1, 255],
          headers: {'content-type': 'application/json'},
        ),
      ]);

      final bytes = await client(http).file.download('avatars', 'fil_1');

      expect(bytes, isA<Uint8List>());
      expect(bytes, [0, 1, 255]);
      final sent = http.sent.single;
      expect(sent.url.path, '/v1/storage/avatars/files/fil_1/content');
      expect(sent.header('Accept'), '*/*');
    });

    test('an empty file answers no bytes, not null', () async {
      final http = FakeHttp([raw(200)]);

      expect(await client(http).file.download('avatars', 'fil_1'), isEmpty);
    });

    test('a problem is still an OrvanoApiException', () async {
      final http = FakeHttp([problem(404, 'storage.file_not_found')]);

      await expectLater(
        client(http).file.download('avatars', 'fil_1'),
        throwsA(
          isA<OrvanoApiException>().having(
            (e) => e.code,
            'code',
            'storage.file_not_found',
          ),
        ),
      );
    });
  });
}
