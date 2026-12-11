/**
 * An image transform for a file link (spec 0049): a resized or converted copy of a JPEG, PNG, WebP or GIF image.
 * Every field is optional; a transform with none set asks for nothing.
 */
export type ImageTransform = {
  /** The largest width in pixels, 1 to 16384 (the server's own limit, 4096 by default, may be lower). Never enlarges. */
  readonly width?: number;
  /** The largest height in pixels, like `width`. With only one of the two the image fits inside, keeping its shape. */
  readonly height?: number;
  /** How the image fills a width by height box: `cover` (the default, crops the centre), `contain` or `fill`. */
  readonly fit?: "cover" | "contain" | "fill";
  /** The output format: `origin` (the default: as stored, PNG for a GIF), `jpeg`, `png` or `webp`. */
  readonly format?: "origin" | "jpeg" | "png" | "webp";
  /** The JPEG or WebP quality, 1 to 100 (default 80). Ignored for PNG. */
  readonly quality?: number;
};

const fits = new Set(["cover", "contain", "fill"]);
const formats = new Set(["origin", "jpeg", "png", "webp"]);

function whole(name: string, value: number, max: number): string {
  if (!Number.isInteger(value) || value < 1 || value > max) {
    throw new RangeError(`${name} must be a whole number from 1 to ${max}.`);
  }
  return String(value);
}

/**
 * The query text of a transform, with the set parameters in the order `w`, `h`, `fit`, `format`, `q` (no leading `?`),
 * or `""` when none is set. Throws a `RangeError` for a value the server would refuse, before any URL is built.
 */
export function imageTransformQuery(
  transform: ImageTransform | undefined,
): string {
  if (transform === undefined) {
    return "";
  }
  const parts: string[] = [];
  if (transform.width !== undefined) {
    parts.push(`w=${whole("width", transform.width, 16384)}`);
  }
  if (transform.height !== undefined) {
    parts.push(`h=${whole("height", transform.height, 16384)}`);
  }
  if (transform.fit !== undefined) {
    if (!fits.has(transform.fit)) {
      throw new RangeError("fit must be cover, contain or fill.");
    }
    parts.push(`fit=${transform.fit}`);
  }
  if (transform.format !== undefined) {
    if (!formats.has(transform.format)) {
      throw new RangeError("format must be origin, jpeg, png or webp.");
    }
    parts.push(`format=${transform.format}`);
  }
  if (transform.quality !== undefined) {
    parts.push(`q=${whole("quality", transform.quality, 100)}`);
  }
  return parts.join("&");
}
