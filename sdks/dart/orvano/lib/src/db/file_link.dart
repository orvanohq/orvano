/// A file column's value as a row answers it (spec 0051): the file's `fil_` ID, a link that works with no
/// credential, and when that link expires.
///
/// [url] is a signed link until [expiresAt], or a public bucket's plain link with no [expiresAt]. It is `null` when
/// the file is gone or the reader may not read it; the row still answers [id]. Write the column back with [id].
final class OrvanoFileLink {
  /// Creates a link value.
  const OrvanoFileLink({required this.id, this.url, this.expiresAt});

  /// Reads `{"id", "url", "expires_at"}` as the API answers it. Throws a [FormatException] for any other shape.
  factory OrvanoFileLink.fromJson(Map<String, Object?> json) {
    final id = json['id'];
    final url = json['url'];
    final expires = json['expires_at'];
    if (id is! String) {
      throw FormatException(
        'A file link needs id as a string, got ${id.runtimeType}.',
      );
    }
    if (url != null && url is! String) {
      throw FormatException(
        'A file link needs url as a string or null, got ${url.runtimeType}.',
      );
    }
    DateTime? expiresAt;
    if (expires != null) {
      final parsed = expires is String ? DateTime.tryParse(expires) : null;
      if (parsed == null) {
        throw FormatException(
          'A file link needs expires_at as a date and time or null, got $expires.',
        );
      }
      expiresAt = parsed.toUtc();
    }
    return OrvanoFileLink(id: id, url: url as String?, expiresAt: expiresAt);
  }

  /// The file's ID (`fil_…`): what a write sends.
  final String id;

  /// A link to the file that needs no credential, or `null`.
  final String? url;

  /// When [url] stops working, in UTC; `null` for a public bucket's link or no link.
  final DateTime? expiresAt;

  /// The value as the API answers it.
  Map<String, Object?> toJson() => <String, Object?>{
    'id': id,
    'url': url,
    'expires_at': expiresAt == null ? null : _encode(expiresAt!),
  };

  @override
  bool operator ==(Object other) =>
      other is OrvanoFileLink &&
      other.id == id &&
      other.url == url &&
      other.expiresAt == expiresAt;

  @override
  int get hashCode => Object.hash(id, url, expiresAt);

  @override
  String toString() => 'OrvanoFileLink($id)';

  static String _encode(DateTime value) {
    final utc = value.toUtc();
    String pad(int n, [int width = 2]) => n.toString().padLeft(width, '0');
    return '${pad(utc.year, 4)}-${pad(utc.month)}-${pad(utc.day)}'
        'T${pad(utc.hour)}:${pad(utc.minute)}:${pad(utc.second)}'
        '.${pad(utc.millisecond * 1000 + utc.microsecond, 6)}Z';
  }
}
