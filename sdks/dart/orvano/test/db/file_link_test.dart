import 'package:orvano/orvano.dart';
import 'package:test/test.dart';

import '../types/orvano_types.dart';
import 'typed_test.dart' show row;

void main() {
  const link = <String, Object?>{
    'id': 'fil_01jd8x3k9m2n4p5q6r7s8t9v0w',
    'url':
        'https://api.example.com/v1/storage/files/p/b/f?expires=1&signature=s',
    'expires_at': '2026-01-02T04:05:00.000000Z',
  };

  test('a file column reads as its link and writes back the same JSON', () {
    final post = Post.fromJson(Map<String, Object?>.of(row)..['cover'] = link);
    final cover = post.cover!;
    expect(cover.id, 'fil_01jd8x3k9m2n4p5q6r7s8t9v0w');
    expect(cover.url, link['url']);
    expect(cover.expiresAt, DateTime.utc(2026, 1, 2, 4, 5));
    expect(post.toJson()['cover'], link);
    expect(Post.fromJson(post.toJson()), post);
  });

  test('a link with no url or expiry reads as nulls', () {
    final none = OrvanoFileLink.fromJson(const {
      'id': 'fil_01jd8x3k9m2n4p5q6r7s8t9v0w',
      'url': null,
      'expires_at': null,
    });
    expect(none.url, isNull);
    expect(none.expiresAt, isNull);
    expect(none, const OrvanoFileLink(id: 'fil_01jd8x3k9m2n4p5q6r7s8t9v0w'));
  });

  test('a wrong shape names the table and column', () {
    for (final bad in <Object?>[
      'fil_01jd8x3k9m2n4p5q6r7s8t9v0w',
      <String, Object?>{'url': null},
      <String, Object?>{'id': 'fil_x', 'url': 3},
      <String, Object?>{'id': 'fil_x', 'expires_at': 'soon'},
    ]) {
      expect(
        () => Post.fromJson(Map<String, Object?>.of(row)..['cover'] = bad),
        throwsA(
          isA<FormatException>().having(
            (e) => e.message,
            'message',
            contains('posts.cover'),
          ),
        ),
      );
    }
  });
}
