/// Whether this program was compiled for the web, where browsers refuse a `User-Agent` and a server key must never
/// ship (spec 0020, AC-2, AC-3).
const bool isWebPlatform = bool.fromEnvironment('dart.library.js_interop');
