/// How a transformed image fills its box (spec 0049).
enum OrvanoImageFit {
  /// Fills the box and crops the centre (the default).
  cover,

  /// Fits inside the box, keeping the shape.
  contain,

  /// Stretches to the box.
  fill,
}

/// The output format of a transformed image (spec 0049).
enum OrvanoImageFormat {
  /// As stored (PNG for a GIF), the default.
  origin,
  jpeg,
  png,
  webp,
}

/// An image transform for a file link (spec 0049): a resized or converted copy of a JPEG, PNG, WebP or GIF image.
/// Every field is optional; a transform with none set asks for nothing.
final class OrvanoImageTransform {
  /// A transform. The values are checked when a link is built.
  const OrvanoImageTransform({
    this.width,
    this.height,
    this.fit,
    this.format,
    this.quality,
  });

  /// The largest width in pixels, 1 to 16384 (the server's own limit, 4096 by default, may be lower). Never enlarges.
  final int? width;

  /// The largest height in pixels, like [width]. With only one of the two the image fits inside, keeping its shape.
  final int? height;

  /// How the image fills a [width] by [height] box ([OrvanoImageFit.cover] by default).
  final OrvanoImageFit? fit;

  /// The output format ([OrvanoImageFormat.origin] by default).
  final OrvanoImageFormat? format;

  /// The JPEG or WebP quality, 1 to 100 (80 by default). Ignored for PNG.
  final int? quality;

  /// The query parameters, in the order `w`, `h`, `fit`, `format`, `q`. Throws a [RangeError] for a value the server
  /// would refuse.
  Map<String, String> get query {
    final parameters = <String, String>{};
    if (width case final value?) {
      parameters['w'] = _whole('width', value, 16384);
    }
    if (height case final value?) {
      parameters['h'] = _whole('height', value, 16384);
    }
    if (fit case final value?) {
      parameters['fit'] = value.name;
    }
    if (format case final value?) {
      parameters['format'] = value.name;
    }
    if (quality case final value?) {
      parameters['q'] = _whole('quality', value, 100);
    }
    return parameters;
  }

  static String _whole(String name, int value, int max) {
    RangeError.checkValueInInterval(value, 1, max, name);
    return '$value';
  }
}
