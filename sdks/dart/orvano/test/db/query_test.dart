import 'package:orvano/orvano.dart';
import 'package:test/test.dart';

import '../fake_transport.dart';

OrvanoDb dbOn(FakeTransport transport) => OrvanoDb(RowService(transport));

const notFound = OrvanoApiException(status: 404, code: 'db.row_not_found');

void main() {
  test(
    'a chained query sends one filter, sort, select, limit and cursor',
    () async {
      final transport = FakeTransport([
        {'data': <Object?>[], 'next_cursor': null},
      ]);

      await dbOn(transport)
          .from('posts')
          .select('id, title,\n author_id(name)')
          .eq('published', true)
          .gt('views', 10)
          .inList('status', ['draft', 'in review'])
          .contains('title', 'say "hi", (now)')
          .isNull('body', false)
          .gte('published_at', DateTime.utc(2026, 1, 2, 3, 4, 5, 6, 7))
          .order('created_at', desc: true)
          .order('title')
          .limit(20)
          .cursor('c1')
          .get();

      final call = transport.only;
      expect(call.operation, 'row.list');
      expect(call.path, '/v1/db/default/posts');
      expect(call.query, {
        'filter':
            'published.eq.true,views.gt.10,status.in.("draft","in review"),'
            r'title.contains."say \"hi\", (now)",body.is_null.false,'
            'published_at.gte."2026-01-02T03:04:05.006007Z"',
        'sort': '-created_at,title',
        'select': 'id,title,author_id(name)',
        'limit': '20',
        'cursor': 'c1',
      });
    },
  );

  test('a query is immutable', () {
    final posts = dbOn(FakeTransport()).from('posts');
    final filtered = posts.eq('title', 'x');

    expect(posts.toParams(), isEmpty);
    expect(filtered.toParams(), {'filter': 'title.eq."x"'});
  });

  test('values encode by the rules of AC-14', () {
    final posts = dbOn(FakeTransport()).from('posts');
    String filter(RowQuery query) => query.toParams()['filter']! as String;

    expect(filter(posts.eq('a', '12')), 'a.eq."12"');
    expect(filter(posts.eq('a', r'a\b')), r'a.eq."a\\b"');
    expect(filter(posts.eq('a', -3)), 'a.eq.-3');
    expect(filter(posts.eq('a', false)), 'a.eq.false');
    expect(
      filter(posts.eq('a', DateTime.utc(5))),
      'a.eq."0005-01-01T00:00:00.000000Z"',
    );
    expect(
      filter(posts.eq('a', DateTime.parse('2026-06-01T12:00:00+02:00'))),
      'a.eq."2026-06-01T10:00:00.000000Z"',
    );
    expect(() => posts.eq('a', 1.5), throwsArgumentError);
    expect(() => posts.eq('a', DateTime.utc(10000)), throwsArgumentError);
    expect(() => posts.eq('a', <Object>[]), throwsArgumentError);
    expect(() => posts.inList('a', []), throwsArgumentError);
  });

  test('all walks every page from the cursor with the limit', () async {
    final transport = FakeTransport([
      {
        'data': [
          {'id': 'a'},
        ],
        'next_cursor': 'c2',
      },
      {
        'data': [
          {'id': 'b'},
        ],
        'next_cursor': null,
      },
    ]);

    final rows = await dbOn(
      transport,
    ).from('posts').eq('done', true).limit(1).cursor('c1').all().toList();

    expect(rows.map((row) => row['id']), ['a', 'b']);
    expect(transport.calls.map((call) => call.query['cursor']), ['c1', 'c2']);
    expect(transport.calls.map((call) => call.query['limit']), ['1', '1']);
  });

  test('count sends only the filter', () async {
    final transport = FakeTransport([
      {'count': 7},
    ]);

    final count = await dbOn(
      transport,
    ).from('posts').eq('done', true).order('title').select('id').count();

    expect(count, 7);
    expect(transport.only.path, '/v1/db/default/posts/count');
    expect(transport.only.query, {'filter': 'done.eq.true'});
  });

  test('find answers the row, or null only for db.row_not_found', () async {
    final transport = FakeTransport([
      {'id': 'r1'},
      notFound,
      const OrvanoApiException(status: 403, code: 'auth.forbidden'),
    ]);
    final posts = dbOn(transport).from('posts');

    expect(await posts.find('r1'), {'id': 'r1'});
    expect(await posts.find('r2'), isNull);
    await expectLater(posts.find('r3'), throwsA(isA<OrvanoApiException>()));
  });

  test('writes call the row service with the select and the key', () async {
    final transport = FakeTransport([
      {'id': 'r1', 'title': 'Hi'},
      {'id': 'r1', 'title': 'Bye'},
      null,
    ]);
    final db = dbOn(transport);

    await db.from('posts').select('id,title').insert({
      'title': 'Hi',
    }, idempotencyKey: 'k1');
    await db.from('posts').update('r1', {'title': 'Bye'});
    await db.from('posts').delete('r1');

    final [create, update, remove] = transport.calls;
    expect(create.operation, 'row.create');
    expect(create.body, {'title': 'Hi'});
    expect(create.query, {'select': 'id,title'});
    expect(create.idempotencyKey, 'k1');
    expect(update.operation, 'row.update');
    expect(update.path, '/v1/db/default/posts/r1');
    expect(remove.operation, 'row.delete');
  });

  test(
    'a create answered with only the id throws OrvanoRowHiddenException',
    () async {
      final transport = FakeTransport([
        {'id': 'r9'},
        {'id': 'r9'},
        {
          'data': [
            {'id': 'a', 'title': 'A'},
            {'id': 'b'},
          ],
        },
      ]);
      final posts = dbOn(transport).from('posts');

      await expectLater(
        posts.insert({'title': 'x'}),
        throwsA(
          isA<OrvanoRowHiddenException>().having((e) => e.ids, 'ids', ['r9']),
        ),
      );
      expect(await posts.select('id').insert({'title': 'x'}), {'id': 'r9'});
      await expectLater(
        posts.insertMany([
          {'title': 'A'},
          {'title': 'B'},
        ]),
        throwsA(
          isA<OrvanoRowHiddenException>()
              .having((e) => e.ids, 'ids', ['a', 'b'])
              .having((e) => e.results.last, 'results', {'id': 'b'}),
        ),
      );
    },
  );

  test('insertId selects only the id', () async {
    final transport = FakeTransport([
      {'id': 'r5'},
    ]);

    expect(
      await dbOn(transport).from('posts').select('*').insertId({'title': 'x'}),
      'r5',
    );
    expect(transport.only.query, {'select': 'id'});
  });

  test(
    'writes refuse a query holding filters, an order, a limit or a cursor',
    () {
      final transport = FakeTransport();
      final posts = dbOn(transport).from('posts');

      expect(() => posts.eq('a', 1).insert({}), throwsStateError);
      expect(() => posts.order('a').update('r', {}), throwsStateError);
      expect(() => posts.limit(1).delete('r'), throwsStateError);
      expect(() => posts.cursor('c').insertMany([]), throwsStateError);
      expect(() => posts.isNull('a').insertId({}), throwsStateError);
      expect(transport.calls, isEmpty);
    },
  );

  // Spec 0094, AC-25: from() is the default database; database(name) picks another one.
  test('database(name) queries that database and refuses a bad name', () async {
    final transport = FakeTransport([
      {'data': <Object?>[], 'next_cursor': null},
      {'count': 2},
    ]);
    final db = dbOn(transport);

    await db.database('analytics').from('events').limit(5).page();
    expect(transport.calls[0].path, '/v1/db/analytics/events');
    expect(await db.database('default').from('events').count(), 2);
    expect(transport.calls[1].path, '/v1/db/default/events/count');
    expect(db.database('analytics').name, 'analytics');
    expect(() => db.database('Analytics'), throwsArgumentError);
    expect(() => db.database('a' * 33), throwsArgumentError);
  });
}
