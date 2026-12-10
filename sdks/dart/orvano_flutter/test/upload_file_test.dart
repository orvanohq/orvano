import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

/// `OrvanoUploadFile.fromFile` (spec 0045, AC-21): a ranged upload over the file, read range by range.
void main() {
  late Directory folder;

  setUp(() async {
    folder = await Directory.systemTemp.createTemp('orvano_upload_');
  });

  tearDown(() async {
    await folder.delete(recursive: true);
  });

  test('reads the file range by range and names it after the file', () async {
    final file = File('${folder.path}/clip.mov');
    await file.writeAsBytes([for (var i = 0; i < 1000; i++) i % 256]);

    final upload = await OrvanoUploadFile.fromFile(
      file,
      contentType: 'video/quicktime',
    );

    expect(upload.length, 1000);
    expect(upload.fileName, 'clip.mov');
    expect(upload.contentType, 'video/quicktime');
    expect(upload.isReplayable, isTrue);
    expect(await upload.range(10, 13), [10, 11, 12]);
    expect(await upload.range(998, 1000), [998 % 256, 999 % 256]);
    // Any range again, in any order: what a resume needs.
    expect(await upload.range(10, 12), [10, 11]);
  });

  test('takes a given file name', () async {
    final file = File('${folder.path}/a.bin');
    await file.writeAsBytes([1, 2, 3]);
    final upload = await OrvanoUploadFile.fromFile(file, fileName: 'b.bin');
    expect(upload.fileName, 'b.bin');
  });
}
