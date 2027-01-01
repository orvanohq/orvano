import 'package:orvano/orvano.dart';
import 'package:test/test.dart';

import '../fake_transport.dart';
import '../types/orvano_types.dart';

final row = <String, Object?>{
  'id': 'p1',
  'created_at': '2026-01-02T03:04:05.123456Z',
  'updated_at': '2026-01-02T03:04:05.123456Z',
  'owner_id': null,
  'title': 'Hi',
  'body': null,
  'status': 'draft',
  'published': true,
  'views': 3,
  'price': '9.50',
  'meta': {
    'tags': ['a'],
  },
  'cover': null,
  'published_at': null,
  'author_id': 'a1',
  'parent_id': null,
  'class': 'x',
};

void main() {
  test('where builds filters from typed columns', () async {
    final transport = FakeTransport([
      {'data': <Object?>[], 'next_cursor': null},
    ]);

    await OrvanoDb(RowService(transport))
        .table(Tables.posts)
        .where(Tables.posts.published.eq(true))
        .where(Tables.posts.views.gt(10))
        .where(Tables.posts.title.contains('hi'))
        .where(
          Tables.posts.status.inList([PostStatus.draft, PostStatus.inReview]),
        )
        .where(Tables.posts.body.isNull())
        .where(Tables.posts.meta.isNull(false))
        .where(Tables.posts.publishedAt.lt(DateTime.utc(2026)))
        .where(Tables.posts.ownerId.neq('usr_1'))
        .order(Tables.posts.createdAt, desc: true)
        .order(Tables.posts.published)
        .expand(Tables.posts.author)
        .expand(Tables.posts.author)
        .limit(5)
        .get();

    expect(transport.only.query, {
      'filter':
          'published.eq.true,views.gt.10,title.contains."hi",'
          'status.in.("draft","in review"),body.is_null.true,meta.is_null.false,'
          'published_at.lt."2026-01-01T00:00:00.000000Z",owner_id.neq."usr_1"',
      'sort': '-created_at,published',
      'select': '*,author:author_id(*)',
      'limit': '5',
    });
  });

  test('a page decodes rows and their expansions', () async {
    final transport = FakeTransport([
      {
        'data': [
          {
            ...row,
            'author': {
              'id': 'a1',
              'created_at': '2026-01-01T00:00:00Z',
              'updated_at': '2026-01-01T00:00:00Z',
              'owner_id': null,
              'name': 'Ada',
              'bio': null,
              'settings': <String, Object?>{},
              'born_on': null,
            },
          },
        ],
        'next_cursor': 'c2',
      },
    ]);

    final page = await OrvanoDb(
      RowService(transport),
    ).table(Tables.posts).expand(Tables.posts.author).page();

    final post = page.data.single;
    expect(page.nextCursor, 'c2');
    expect(post.status, PostStatus.draft);
    expect(post.createdAt, DateTime.utc(2026, 1, 2, 3, 4, 5, 123, 456));
    expect(post.author?.name, 'Ada');
    expect(post.parent, isNull);
    expect(post.class$, 'x');
  });

  test(
    'fromJson reads a missing nullable key as null and refuses a bad required one',
    () {
      final missing = Map<String, Object?>.of(row)
        ..remove('body')
        ..remove('cover')
        ..['extra'] = 1;
      expect(Post.fromJson(missing).body, isNull);

      expect(
        () => Post.fromJson(Map.of(row)..remove('title')),
        throwsA(
          isA<FormatException>().having(
            (e) => e.message,
            'message',
            contains('posts.title'),
          ),
        ),
      );
      expect(
        () => Post.fromJson(Map.of(row)..['views'] = '3'),
        throwsA(
          isA<FormatException>().having(
            (e) => e.message,
            'message',
            contains('posts.views'),
          ),
        ),
      );
    },
  );

  test(
    'rows compare by value, json included, and round trip through toJson',
    () {
      final a = Post.fromJson(row);
      final b = Post.fromJson(Map.of(row));

      expect(a, b);
      expect(a.hashCode, b.hashCode);
      expect(a.toJson()['created_at'], '2026-01-02T03:04:05.123456Z');
      expect(Post.fromJson(a.toJson()), a);
      expect(a.toJson().containsKey('author'), isFalse);
    },
  );

  test('a row with columns named other and override compares by value', () {
    final mark = <String, Object?>{
      ...row,
      'title_set': true,
      'kind': 'clone',
      'other': 'x',
      'override': 'y',
    };

    final a = Mark.fromJson(mark);

    expect(a, Mark.fromJson(Map.of(mark)));
    expect(a, isNot(Mark.fromJson({...mark, 'other': 'z'})));
    expect(a, isNot(Mark.fromJson({...mark, 'override': 'z'})));
    expect(a.toJson()['override'], 'y');
    expect(const MarkUpdate(override$: 'z').toJson(), {'override': 'z'});
    expect(Tables.marks.override$.name, 'override');
  });

  test('Insert and Update send only what is given, and clear sends null', () {
    expect(const PostInsert(title: 'Hi').toJson(), {'title': 'Hi'});
    expect(
      PostInsert(
        title: 'Hi',
        status: PostStatus.published,
        publishedAt: DateTime.utc(2026),
        clear: {Tables.posts.body},
      ).toJson(),
      {
        'title': 'Hi',
        'status': 'published',
        'published_at': '2026-01-01T00:00:00.000000Z',
        'body': null,
      },
    );
    expect(PostUpdate(views: 4, clear: {Tables.posts.price}).toJson(), {
      'views': 4,
      'price': null,
    });
    expect(const EventsRowInsert().toJson(), isEmpty);
    expect(
      () => PostUpdate(clear: {Tables.posts.title}).toJson(),
      throwsArgumentError,
    );
    expect(
      () => PostUpdate(body: 'x', clear: {Tables.posts.body}).toJson(),
      throwsArgumentError,
    );
  });

  test('typed writes send toJson and decode the answer', () async {
    final transport = FakeTransport([
      row,
      {
        'data': [row],
      },
      row,
      {'id': 'p2'},
    ]);
    final posts = OrvanoDb(RowService(transport)).table(Tables.posts);

    final made = await posts.insert(const PostInsert(title: 'Hi'));
    final many = await posts.insertMany([const PostInsert(title: 'Hi')]);
    final changed = await posts.update('p1', const PostUpdate(published: true));

    expect(made.id, 'p1');
    expect(many.single.title, 'Hi');
    expect(changed.published, isTrue);
    expect(transport.calls[0].body, {'title': 'Hi'});
    expect(transport.calls[1].body, {
      'rows': [
        {'title': 'Hi'},
      ],
    });
    expect(transport.calls[2].body, {'published': true});
    await expectLater(
      posts.insert(const PostInsert(title: 'x')),
      throwsA(isA<OrvanoRowHiddenException>()),
    );
  });

  test('enums list their values', () {
    expect(PostStatus.values, [
      PostStatus.draft,
      PostStatus.published,
      PostStatus.inReview,
    ]);
    expect(PostStatus.inReview.value, 'in review');
  });
}
