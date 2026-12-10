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
}
