import 'equality.dart';

/// One page of a cursor list. [nextCursor] is null on the last page.
final class Page<T> {
  /// One page.
  const Page({required this.data, required this.nextCursor});

  /// Reads a page, each item with [item].
  factory Page.fromJson(
    Map<String, Object?> json,
    T Function(Object? item) item,
  ) => Page(
    data: (json['data'] as List<Object?>).map(item).toList(),
    nextCursor: json['next_cursor'] as String?,
  );

  /// The items of this page, in order.
  final List<T> data;

  /// The cursor of the next page, or null on the last page.
  final String? nextCursor;

  @override
  bool operator ==(Object other) =>
      other is Page<T> &&
      jsonEquals(data, other.data) &&
      nextCursor == other.nextCursor;

  @override
  int get hashCode => Object.hash(jsonHash(data), nextCursor);
}

/// Walks every page: calls `fetchPage(null)`, yields each item of `data` in order, then calls again with
/// `nextCursor` until it is null. An error from any page reaches the listener.
Stream<T> walkPages<T>(
  Future<Page<T>> Function(String? cursor) fetchPage,
) async* {
  String? cursor;
  do {
    final page = await fetchPage(cursor);
    yield* Stream.fromIterable(page.data);
    cursor = page.nextCursor;
  } while (cursor != null);
}
