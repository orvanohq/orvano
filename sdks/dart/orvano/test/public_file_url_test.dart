import 'package:orvano/orvano.dart';
import 'package:test/test.dart';

import 'support/clients.dart';
import 'support/fake_http.dart';

/// The plain link to a public bucket's file (spec 0043, AC-19).
void main() {
  test('publicFileUrl builds the link and sends nothing', () async {
    final http = FakeHttp();
    final orvano = Orvano(
      endpoint: endpoint,
      project: project,
      httpClient: http,
    );
    expect(
      orvano
          .publicFileUrl('photos', 'fil_01hzy0000000000000000000a')
          .toString(),
      '$endpoint/v1/storage/files/$project/photos/fil_01hzy0000000000000000000a',
    );
    expect(orvano.publicFileUrl('a b', 'x/y').path, endsWith('/a%20b/x%2Fy'));
    expect(http.sent, isEmpty);
    await orvano.close();
  });
  test(
    'publicFileUrl appends a transform in a fixed order (spec 0049)',
    () async {
      final orvano = Orvano(endpoint: endpoint, project: project);
      expect(
        orvano
            .publicFileUrl(
              'photos',
              'f',
              transform: const OrvanoImageTransform(
                quality: 70,
                format: OrvanoImageFormat.webp,
                fit: OrvanoImageFit.contain,
                height: 20,
                width: 10,
              ),
            )
            .toString(),
        '$endpoint/v1/storage/files/$project/photos/f?w=10&h=20&fit=contain&format=webp&q=70',
      );
      expect(
        orvano
            .publicFileUrl(
              'photos',
              'f',
              transform: const OrvanoImageTransform(),
            )
            .toString(),
        '$endpoint/v1/storage/files/$project/photos/f',
      );
      await orvano.close();
    },
  );

  test('publicFileUrl refuses a transform the server would refuse', () async {
    final orvano = Orvano(endpoint: endpoint, project: project);
    for (final transform in const [
      OrvanoImageTransform(width: 0),
      OrvanoImageTransform(height: 16385),
      OrvanoImageTransform(quality: 0),
      OrvanoImageTransform(quality: 101),
    ]) {
      expect(
        () => orvano.publicFileUrl('photos', 'f', transform: transform),
        throwsRangeError,
      );
    }
    await orvano.close();
  });
}
