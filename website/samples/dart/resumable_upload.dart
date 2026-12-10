// Uploads a large file from disk with a server key. Above 10 MiB, file.upload sends it in chunks over tus and
// resumes after a dropped connection by itself; a ranged upload reads only the part each chunk needs. In a Flutter
// app, OrvanoUploadFile.fromFile(file) from orvano_flutter builds the same ranged upload.
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_KEY=ork_... dart run resumable_upload.dart video.mp4
// The key needs the scope storage.write, and the project needs a bucket named videos.
import 'dart:io';

import 'package:orvano/server.dart';

Future<void> main(List<String> arguments) async {
  final endpoint = Platform.environment['ORVANO_URL'];
  final project = Platform.environment['ORVANO_PROJECT'];
  final apiKey = Platform.environment['ORVANO_KEY'];
  if (endpoint == null ||
      project == null ||
      apiKey == null ||
      arguments.length != 1) {
    stderr.writeln(
      'Set ORVANO_URL, ORVANO_PROJECT and ORVANO_KEY, and name one file to upload.',
    );
    exit(1);
  }

  final file = File(arguments.single);
  final orvano = OrvanoServer(
    endpoint: endpoint,
    project: project,
    apiKey: apiKey,
  );
  try {
    final upload = OrvanoUpload.ranged(
      length: await file.length(),
      fileName: file.uri.pathSegments.last,
      contentType: 'video/mp4',
      read: (start, end) => file.openRead(start, end),
    );
    final stored = await orvano.file.upload(
      'videos',
      file: upload,
      onProgress: (sent, total) =>
          print('${(sent * 100 / total).round()}% stored'),
      // Keep this to continue the same file later with uploadUrl.
      onUploadCreated: (address) => print('upload at $address'),
    );
    print('stored ${stored.name}: ${stored.size} bytes, ${stored.sha256}');
  } on OrvanoApiException catch (error) {
    stderr.writeln('${error.code}: ${error.detail} ${error.hint}');
    exitCode = 1;
  } finally {
    await orvano.close();
  }
}
