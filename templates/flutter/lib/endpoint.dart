import 'package:flutter/foundation.dart';

/// The address the app calls for [url] on [platform]. The Android emulator
/// reaches your machine at 10.0.2.2, so a `localhost` or `127.0.0.1` server
/// is swapped for it there; every other address is used as it is.
String endpointFor(String url, TargetPlatform platform) {
  if (platform != TargetPlatform.android) {
    return url;
  }
  final uri = Uri.parse(url);
  if (uri.host != 'localhost' && uri.host != '127.0.0.1') {
    return url;
  }
  return uri.replace(host: '10.0.2.2').toString();
}
