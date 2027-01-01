import 'dart:async';
import 'dart:convert';

import 'package:http/http.dart' as http;
import 'package:orvano/server.dart';
import 'package:test/test.dart';

import 'support/clients.dart';
import 'support/fake_http.dart';

/// Resumable uploads over tus (spec 0045, AC-21, AC-22): the mode choice, chunking, and the retry and resume rules.
void main() {
  const chunk = 256 * 1024;
  const uploadId = 'upl_01hzy0000000000000000000ab';
  const location = '/v1/storage/photos/uploads/$uploadId';

  Map<String, Object?> storedFile(int size) => {
    'id': 'fil_1',
    'bucket': 'photos',
    'bucket_id': 'bkt_1',
    'name': 'big.bin',
    'size': size,
    'mime_type': 'application/octet-stream',
    'sha256': 'abc',
    'owner_id': null,
    'metadata': <String, Object?>{},
    'created_at': '2026-12-06T12:00:00Z',
    'updated_at': '2026-12-06T12:00:00Z',
  };

  Reply finished(int size) => json({
    'id': uploadId,
    'bucket': 'photos',
    'bucket_id': 'bkt_1',
    'name': 'big.bin',
    'length': size,
    'offset': size,
    'expires_at': '2026-12-07T12:00:00Z',
    'created_at': '2026-12-06T12:00:00Z',
    'file': storedFile(size),
  });

  Reply tus(int status, Map<String, String> headers) =>
      raw(status, headers: {'tus-resumable': '1.0.0', ...headers});

  Reply created() => tus(201, {'location': location, 'upload-offset': '0'});

  Reply head(int offset, int length) =>
      tus(200, {'upload-offset': '$offset', 'upload-length': '$length'});

  /// Checks a PATCH's offset and body, then answers the next offset.
  Reply append(int offset, int size, {bool done = false}) => (sent) async {
    expect(sent.method, 'PATCH');
    expect(sent.url.path, location);
    expect(sent.header('Upload-Offset'), '$offset');
    expect(sent.header('Tus-Resumable'), '1.0.0');
    expect(sent.header('Content-Type'), 'application/offset+octet-stream');
    expect(sent.bytes.length, size);
    expect(sent.bytes.first, offset % 251);
    return http.StreamedResponse(
      const Stream.empty(),
      204,
      headers: {
        'upload-offset': '${offset + size}',
        if (done) 'orvano-file-id': 'fil_1',
      },
    );
  };

  Uint8List bytes(int size) =>
      Uint8List.fromList([for (var i = 0; i < size; i++) i % 251]);

  OrvanoUpload upload(int size) =>
      OrvanoUpload.bytes(bytes(size), fileName: 'big.bin');

  List<String> methods(FakeHttp fake) => [for (final s in fake.sent) s.method];

  test('a small file uploads in one multipart request', () async {
    final fake = FakeHttp([json(storedFile(10), status: 201)]);
    await server(fake).file.upload('photos', file: upload(10));
    expect(methods(fake), ['POST']);
    expect(fake.sent.single.header('Content-Type'), startsWith('multipart/'));
  });

  test(
    'a file above 10 MiB goes over tus in auto mode, and never with never',
    () async {
      const size = resumableThreshold + 1;
      final once = FakeHttp([json(storedFile(size), status: 201)]);
      await server(once).file.upload(
        'photos',
        file: upload(size),
        resumable: OrvanoResumable.never,
      );
      expect(once.sent.single.url.path, '/v1/storage/photos/files');

      final fake = FakeHttp([
        created(),
        tus(204, {'upload-offset': '$size', 'orvano-file-id': 'fil_1'}),
        finished(size),
      ]);
      await server(
        fake,
      ).file.upload('photos', file: upload(size), chunkSize: 100 * 1024 * 1024);
      expect(methods(fake), ['POST', 'PATCH', 'GET']);
      expect(fake.sent.first.url.path, '/v1/storage/photos/uploads');
    },
  );

  test('the chunk size is checked', () async {
    final fake = FakeHttp();
    expect(
      () => server(fake).file.upload(
        'photos',
        file: upload(10),
        resumable: OrvanoResumable.always,
        chunkSize: 1000,
      ),
      throwsArgumentError,
    );
  });

  test(
    'creates with the metadata, sends every chunk in order and reports progress',
    () async {
      const size = chunk * 2 + 1000;
      final fake = FakeHttp([
        (sent) async {
          expect(sent.method, 'POST');
          expect(sent.header('Upload-Length'), '$size');
          expect(sent.header('Authorization'), 'Bearer $serverKey');
          expect(sent.header('Orvano-Project'), project);
          expect(sent.header('Idempotency-Key'), isNull);
          final pairs = {
            for (final pair in sent.header('Upload-Metadata')!.split(','))
              pair.split(' ')[0]: utf8.decode(
                base64.decode(pair.split(' ')[1]),
              ),
          };
          expect(pairs, {
            'name': 'renamed.bin',
            'filetype': 'application/octet-stream',
            'metadata': '{"album":"trip"}',
          });
          return created()(sent);
        },
        append(0, chunk),
        append(chunk, chunk),
        append(chunk * 2, 1000, done: true),
        finished(size),
      ]);
      final progress = <int>[];
      final addresses = <String>[];
      final file = await server(fake).file.upload(
        'photos',
        file: upload(size),
        name: 'renamed.bin',
        metadata: {'album': 'trip'},
        resumable: OrvanoResumable.always,
        chunkSize: chunk,
        onProgress: (sent, total) => progress.add(sent),
        onUploadCreated: addresses.add,
      );
      expect(file.size, size);
      expect(progress, [0, chunk, chunk * 2, size]);
      expect(addresses, [location]);
    },
  );

  test('a dropped connection asks HEAD and resumes from its offset', () async {
    const size = chunk * 2;
    final world = TestWorld();
    final fake = FakeHttp([
      created(),
      fails(),
      head(1000, size),
      append(1000, chunk),
      append(1000 + chunk, chunk - 1000, done: true),
      finished(size),
    ]);
    await server(fake, world: world).file.upload(
      'photos',
      file: upload(size),
      resumable: OrvanoResumable.always,
      chunkSize: chunk,
    );
    expect(methods(fake), ['POST', 'PATCH', 'HEAD', 'PATCH', 'PATCH', 'GET']);
    expect(world.waits, [Duration.zero]);
  });

  test('an offset mismatch, a busy upload and a 503 resume', () async {
    for (final refusal in [
      problem(409, 'storage.upload_offset_mismatch'),
      problem(423, 'storage.upload_busy', headers: {'retry-after': '1'}),
      problem(503, 'storage.unavailable'),
    ]) {
      const size = chunk;
      final world = TestWorld();
      final fake = FakeHttp([
        created(),
        refusal,
        head(10, size),
        append(10, size - 10, done: true),
        finished(size),
      ]);
      await server(fake, world: world).file.upload(
        'photos',
        file: upload(size),
        resumable: OrvanoResumable.always,
        chunkSize: chunk,
      );
      expect(methods(fake), ['POST', 'PATCH', 'HEAD', 'PATCH', 'GET']);
    }
  });

  test('the waits grow while nothing moves, up to the last', () async {
    const size = chunk;
    final world = TestWorld();
    final fake = FakeHttp([created()]);
    for (var i = 0; i < 6; i++) {
      fake
        ..add(fails())
        ..add(head(0, size));
    }
    fake.add(fails());
    await expectLater(
      server(fake, world: world).file.upload(
        'photos',
        file: upload(size),
        resumable: OrvanoResumable.always,
        chunkSize: chunk,
      ),
      throwsA(isA<OrvanoNetworkException>()),
    );
    expect(world.waits, [
      for (final seconds in [0, 1, 3, 5, 10, 20]) Duration(seconds: seconds),
    ]);
  });

  test('a refusal that is not about the connection throws at once', () async {
    final fake = FakeHttp([created(), problem(413, 'storage.file_too_large')]);
    await expectLater(
      server(fake).file.upload(
        'photos',
        file: upload(chunk),
        resumable: OrvanoResumable.always,
        chunkSize: chunk,
      ),
      throwsA(
        isA<OrvanoApiException>().having(
          (e) => e.code,
          'code',
          'storage.file_too_large',
        ),
      ),
    );
    expect(methods(fake), ['POST', 'PATCH']);
  });

  test('a lost answer to the last chunk reads upload.get', () async {
    const size = chunk;
    final fake = FakeHttp([
      created(),
      problem(409, 'storage.upload_finished'),
      finished(size),
    ]);
    final file = await server(fake).file.upload(
      'photos',
      file: upload(size),
      resumable: OrvanoResumable.always,
      chunkSize: chunk,
    );
    expect(file.size, size);
    expect(methods(fake), ['POST', 'PATCH', 'GET']);
  });

  test('an upload gone at HEAD starts again, once', () async {
    const size = chunk;
    final fake = FakeHttp([
      created(),
      fails(),
      raw(404),
      created(),
      append(0, size, done: true),
      finished(size),
    ]);
    await server(fake).file.upload(
      'photos',
      file: upload(size),
      resumable: OrvanoResumable.always,
      chunkSize: chunk,
    );
    expect(methods(fake), ['POST', 'PATCH', 'HEAD', 'POST', 'PATCH', 'GET']);
  });

  test(
    'uploadUrl continues an open upload of the same size, else starts anew',
    () async {
      const size = chunk;
      final fake = FakeHttp([
        head(100, size),
        append(100, size - 100, done: true),
        finished(size),
      ]);
      await server(fake).file.upload(
        'photos',
        file: upload(size),
        resumable: OrvanoResumable.always,
        chunkSize: chunk,
        uploadUrl: location,
      );
      expect(methods(fake), ['HEAD', 'PATCH', 'GET']);

      final other = FakeHttp([
        head(100, size + 1),
        created(),
        append(0, size, done: true),
        finished(size),
      ]);
      await server(other).file.upload(
        'photos',
        file: upload(size),
        resumable: OrvanoResumable.always,
        chunkSize: chunk,
        uploadUrl: location,
      );
      expect(methods(other), ['HEAD', 'POST', 'PATCH', 'GET']);

      final elsewhere = FakeHttp([
        created(),
        append(0, size, done: true),
        finished(size),
      ]);
      await server(elsewhere).file.upload(
        'photos',
        file: upload(size),
        resumable: OrvanoResumable.always,
        chunkSize: chunk,
        uploadUrl: '/v1/storage/videos/uploads/$uploadId',
      );
      expect(methods(elsewhere), ['POST', 'PATCH', 'GET']);
    },
  );

  test('a ranged upload reads only the ranges it sends', () async {
    const size = chunk + 10;
    final data = bytes(size);
    final ranges = <(int, int)>[];
    final fake = FakeHttp([
      created(),
      fails(),
      head(5, size),
      append(5, chunk),
      append(5 + chunk, 5, done: true),
      finished(size),
    ]);
    await server(fake).file.upload(
      'photos',
      file: OrvanoUpload.ranged(
        length: size,
        fileName: 'big.bin',
        read: (start, end) {
          ranges.add((start, end));
          return Stream.value(data.sublist(start, end));
        },
      ),
      resumable: OrvanoResumable.always,
      chunkSize: chunk,
    );
    expect(ranges, [(0, chunk), (5, 5 + chunk), (5 + chunk, size)]);
  });

  test('a stream upload resumes within the chunk that was cut', () async {
    const size = chunk * 2;
    final data = bytes(size);
    final fake = FakeHttp([
      created(),
      append(0, chunk),
      fails(),
      head(chunk + 7, size),
      append(chunk + 7, chunk - 7, done: true),
      finished(size),
    ]);
    await server(fake).file.upload(
      'photos',
      file: OrvanoUpload.stream(
        Stream.fromIterable([
          for (var i = 0; i < size; i += 1000)
            data.sublist(i, i + 1000 < size ? i + 1000 : size),
        ]),
        length: size,
        fileName: 'big.bin',
      ),
      resumable: OrvanoResumable.always,
      chunkSize: chunk,
    );
    expect(methods(fake), ['POST', 'PATCH', 'PATCH', 'HEAD', 'PATCH', 'GET']);
  });

  test('a stream upload resumes within any chunk, not only the last', () async {
    const size = chunk * 3;
    final data = bytes(size);
    final fake = FakeHttp([
      created(),
      fails(),
      head(7, size),
      append(7, chunk - 7),
      append(chunk, chunk),
      append(chunk * 2, chunk, done: true),
      finished(size),
    ]);
    await server(fake).file.upload(
      'photos',
      file: OrvanoUpload.stream(
        Stream.fromIterable([
          for (var i = 0; i < size; i += 1000)
            data.sublist(i, i + 1000 < size ? i + 1000 : size),
        ]),
        length: size,
        fileName: 'big.bin',
      ),
      resumable: OrvanoResumable.always,
      chunkSize: chunk,
    );
    expect(methods(fake), [
      'POST',
      'PATCH',
      'HEAD',
      'PATCH',
      'PATCH',
      'PATCH',
      'GET',
    ]);
  });

  test('an upload goes on while every chunk is cut but moves', () async {
    const pieces = 10;
    const piece = chunk ~/ 4;
    const size = piece * pieces;
    final world = TestWorld();
    final fake = FakeHttp([
      created(),
      for (var i = 1; i < pieces; i++) ...[fails(), head(piece * i, size)],
      append(piece * (pieces - 1), piece, done: true),
      finished(size),
    ]);
    await server(fake, world: world).file.upload(
      'photos',
      file: upload(size),
      resumable: OrvanoResumable.always,
      chunkSize: chunk,
    );
    expect(world.waits, [for (var i = 1; i < pieces; i++) Duration.zero]);
  });

  for (final refused in [false, true]) {
    test(
      'a stream upload lets go of its source once ${refused ? 'refused' : 'sent'}',
      () async {
        var canceled = false;
        final source = StreamController<List<int>>(
          onCancel: () => canceled = true,
        );
        final data = bytes(chunk * 2);
        source
          ..add(data.sublist(0, chunk))
          ..add(data.sublist(chunk));
        final fake = FakeHttp([
          created(),
          if (refused)
            problem(413, 'storage.file_too_large')
          else ...[
            append(0, chunk),
            append(chunk, chunk, done: true),
            finished(chunk * 2),
          ],
        ]);
        await server(fake).file
            .upload(
              'photos',
              file: OrvanoUpload.stream(
                source.stream,
                length: data.length,
                fileName: 'big.bin',
              ),
              resumable: OrvanoResumable.always,
              chunkSize: chunk,
            )
            .then<void>((_) {}, onError: (Object _) {});
        expect(canceled, isTrue);
        await source.close().timeout(const Duration(seconds: 2));
      },
    );
  }

  test('the last chunk of a stream is sent again after a cut', () async {
    const size = chunk;
    final fake = FakeHttp([
      created(),
      fails(),
      head(0, size),
      append(0, size, done: true),
      finished(size),
    ]);
    await server(fake).file.upload(
      'photos',
      file: OrvanoUpload.stream(
        Stream.value(bytes(size)),
        length: size,
        fileName: 'big.bin',
      ),
      resumable: OrvanoResumable.always,
      chunkSize: chunk,
    );
    expect(methods(fake), ['POST', 'PATCH', 'HEAD', 'PATCH', 'GET']);
  });

  test('a lost create is sent again, and a refused one is not', () async {
    const size = chunk;
    final world = TestWorld();
    final fake = FakeHttp([
      fails(),
      raw(503),
      created(),
      append(0, size, done: true),
      finished(size),
    ]);
    await server(fake, world: world).file.upload(
      'photos',
      file: upload(size),
      resumable: OrvanoResumable.always,
      chunkSize: chunk,
    );
    expect(methods(fake), ['POST', 'POST', 'POST', 'PATCH', 'GET']);
    expect(world.waits, [Duration.zero, const Duration(seconds: 1)]);

    final refused = FakeHttp([problem(403, 'auth.forbidden')]);
    await expectLater(
      server(refused).file.upload(
        'photos',
        file: upload(size),
        resumable: OrvanoResumable.always,
        chunkSize: chunk,
      ),
      throwsA(isA<OrvanoApiException>()),
    );
    expect(methods(refused), ['POST']);
  });

  test('a kept upload is asked for again after a lost HEAD', () async {
    const size = chunk;
    final fake = FakeHttp([
      fails(),
      head(7, size),
      append(7, size - 7, done: true),
      finished(size),
    ]);
    await server(fake).file.upload(
      'photos',
      file: upload(size),
      resumable: OrvanoResumable.always,
      chunkSize: chunk,
      uploadUrl: location,
    );
    expect(methods(fake), ['HEAD', 'HEAD', 'PATCH', 'GET']);
  });

  test('an upload stays with the user who started it', () async {
    final world = TestWorld()..holdWaits = Completer<void>();
    final fake = FakeHttp([
      json(tokens(1)),
      created(),
      raw(503),
      json(
        tokens(
          2,
          user: userJson(id: 'usr_2'),
          session: sessionJson(id: 'ses_2', userId: 'usr_2'),
        ),
      ),
      raw(404),
      created(),
    ]);
    final orvano = client(fake, world: world);
    await orvano.auth.signInWithPassword(email: 'a@example.com', password: 'p');
    final sending = expectLater(
      orvano.file.upload(
        'photos',
        file: upload(chunk),
        resumable: OrvanoResumable.always,
        chunkSize: chunk,
      ),
      throwsA(
        isA<OrvanoResponseException>().having((e) => e.status, 'status', 503),
      ),
    );
    await Future<void>.delayed(const Duration(milliseconds: 1));
    expect(methods(fake), ['POST', 'POST', 'PATCH']);
    await orvano.auth.signInWithPassword(email: 'b@example.com', password: 'p');
    world.holdWaits!.complete();
    await sending;
    expect(methods(fake), ['POST', 'POST', 'PATCH', 'POST']);
  });

  test('the next chunk of an upload is not sent once its user left', () async {
    final fake = FakeHttp([
      json(tokens(1)),
      created(),
      append(0, chunk),
      raw(204),
    ]);
    final orvano = client(fake);
    await orvano.auth.signInWithPassword(email: 'a@example.com', password: 'p');
    Future<void>? signOut;
    await expectLater(
      orvano.file.upload(
        'photos',
        file: OrvanoUpload.ranged(
          length: chunk * 2,
          fileName: 'big.bin',
          read: (start, end) async* {
            if (start > 0) {
              await (signOut ??= orvano.session.signOut());
            }
            yield bytes(end - start);
          },
        ),
        resumable: OrvanoResumable.always,
        chunkSize: chunk,
      ),
      throwsA(
        isA<OrvanoUserChangedException>().having(
          (e) => e.code,
          'code',
          'sdk.user_changed',
        ),
      ),
    );
    expect(methods(fake), ['POST', 'POST', 'PATCH', 'DELETE']);
  });

  test('a user client with no session uploads in one request', () async {
    const size = resumableThreshold + 1;
    final fake = FakeHttp([json(storedFile(size), status: 201)]);
    await client(fake).file.upload('photos', file: upload(size));
    expect(fake.sent.single.url.path, '/v1/storage/photos/files');
  });
}
