// Typed queries with the Dart SDK (spec 0036). orvano_types.dart beside this file is what
// `orvano types --lang dart --out lib/orvano_types.dart` writes for a project with posts and authors; run it again
// after every migration.
import 'package:orvano/orvano.dart';

import 'orvano_types.dart';

Future<void> typedQueries(Orvano orvano) async {
  // By name, on maps: the same filters, order and select as the Rows API.
  final maps = await orvano.db
      .from('posts')
      .select('id,title,author_id(name)')
      .eq('published', true)
      .order('created_at', desc: true)
      .limit(20)
      .get();
  for (final row in maps) {
    print('${row['title']} by ${row['author']}');
  }

  // Typed, through the generated file: each filter is built on a column, so a wrong op or value does not compile.
  final p = Tables.posts;
  final posts = await orvano.db
      .table(p)
      .where(p.published.eq(true))
      .where(p.status.inList([PostStatus.published, PostStatus.inReview]))
      .where(p.title.contains('hello'))
      .order(p.createdAt, desc: true)
      .expand(p.author)
      .limit(20)
      .get();
  for (final post in posts) {
    print('${post.title} by ${post.author?.name ?? 'nobody'}');
  }

  // Writes: PostInsert sends only what you give it; clear sends null for a nullable column.
  final created = await orvano.db
      .table(p)
      .insert(const PostInsert(title: 'Hello, types'));
  await orvano.db
      .table(p)
      .update(created.id, PostUpdate(views: 1, clear: {p.body}));
  print(await orvano.db.table(p).where(p.views.gte(1)).count());
  await orvano.db.table(p).delete(created.id);

  // A table you may create in but not read answers only the new row's ID.
  try {
    await orvano.db
        .table(Tables.authors)
        .insert(const AuthorInsert(name: 'Ada'));
  } on OrvanoRowHiddenException catch (hidden) {
    print('Created ${hidden.ids.join(', ')}, which you may not read.');
  }
}
