/**
 * Ordered JSON and its writer, byte for byte what .NET writes for `orvano.json` (spec 0098, AC-3). An object is a `Map`
 * and never a plain object, because JavaScript moves keys that look like whole numbers (a bucket named `2024`) to the
 * front.
 */
export type Json =
  null | boolean | number | string | readonly Json[] | JsonObject;
export type JsonObject = ReadonlyMap<string, Json>;

/**
 * The UTF-16 code units .NET's `UnsafeRelaxedJsonEscaping` writes as an escape, in hex: single ones and ranges. A copy
 * of `tools/fixtures/config/export/escapes.json`, which a C# test checks against the encoder and
 * `tests/config-export.spec.ts` against this. Not derived from `\p{…}`: that would follow the browser's Unicode version.
 */
const escapedUnits = `
0000-001f 0022 005c 007f-00a0 0378-0379 0380-0383 038b 038d 03a2 0530 0557-0558 058b-058c 0590 05c8-05cf
05eb-05ee 05f5-05ff 070e 074b-074c 07b2-07bf 07fb-07fc 082e-082f 083f 085c-085d 085f 086b-086f 088f 0892-0896
0984 098d-098e 0991-0992 09a9 09b1 09b3-09b5 09ba-09bb 09c5-09c6 09c9-09ca 09cf-09d6 09d8-09db 09de 09e4-09e5
09ff-0a00 0a04 0a0b-0a0e 0a11-0a12 0a29 0a31 0a34 0a37 0a3a-0a3b 0a3d 0a43-0a46 0a49-0a4a 0a4e-0a50 0a52-0a58
0a5d 0a5f-0a65 0a77-0a80 0a84 0a8e 0a92 0aa9 0ab1 0ab4 0aba-0abb 0ac6 0aca 0ace-0acf 0ad1-0adf 0ae4-0ae5
0af2-0af8 0b00 0b04 0b0d-0b0e 0b11-0b12 0b29 0b31 0b34 0b3a-0b3b 0b45-0b46 0b49-0b4a 0b4e-0b54 0b58-0b5b 0b5e
0b64-0b65 0b78-0b81 0b84 0b8b-0b8d 0b91 0b96-0b98 0b9b 0b9d 0ba0-0ba2 0ba5-0ba7 0bab-0bad 0bba-0bbd 0bc3-0bc5
0bc9 0bce-0bcf 0bd1-0bd6 0bd8-0be5 0bfb-0bff 0c0d 0c11 0c29 0c3a-0c3b 0c45 0c49 0c4e-0c54 0c57 0c5b-0c5c
0c5e-0c5f 0c64-0c65 0c70-0c76 0c8d 0c91 0ca9 0cb4 0cba-0cbb 0cc5 0cc9 0cce-0cd4 0cd7-0cdc 0cdf 0ce4-0ce5 0cf0
0cf4-0cff 0d0d 0d11 0d45 0d49 0d50-0d53 0d64-0d65 0d80 0d84 0d97-0d99 0db2 0dbc 0dbe-0dbf 0dc7-0dc9 0dcb-0dce
0dd5 0dd7 0de0-0de5 0df0-0df1 0df5-0e00 0e3b-0e3e 0e5c-0e80 0e83 0e85 0e8b 0ea4 0ea6 0ebe-0ebf 0ec5 0ec7 0ecf
0eda-0edb 0ee0-0eff 0f48 0f6d-0f70 0f98 0fbd 0fcd 0fdb-0fff 10c6 10c8-10cc 10ce-10cf 1249 124e-124f 1257 1259
125e-125f 1289 128e-128f 12b1 12b6-12b7 12bf 12c1 12c6-12c7 12d7 1311 1316-1317 135b-135c 137d-137f 139a-139f
13f6-13f7 13fe-13ff 1680 169d-169f 16f9-16ff 1716-171e 1737-173f 1754-175f 176d 1771 1774-177f 17de-17df
17ea-17ef 17fa-17ff 181a-181f 1879-187f 18ab-18af 18f6-18ff 191f 192c-192f 193c-193f 1941-1943 196e-196f
1975-197f 19ac-19af 19ca-19cf 19db-19dd 1a1c-1a1d 1a5f 1a7d-1a7e 1a8a-1a8f 1a9a-1a9f 1aae-1aaf 1acf-1aff 1b4d
1bf4-1bfb 1c38-1c3a 1c4a-1c4c 1c8b-1c8f 1cbb-1cbc 1cc8-1ccf 1cfb-1cff 1f16-1f17 1f1e-1f1f 1f46-1f47 1f4e-1f4f
1f58 1f5a 1f5c 1f5e 1f7e-1f7f 1fb5 1fc5 1fd4-1fd5 1fdc 1ff0-1ff1 1ff5 1fff-200a 2028-2029 202f 205f 2065
2072-2073 208f 209d-209f 20c1-20cf 20f1-20ff 218c-218f 242a-243f 244b-245f 2b74-2b75 2b96 2cf4-2cf8 2d26
2d28-2d2c 2d2e-2d2f 2d68-2d6e 2d71-2d7e 2d97-2d9f 2da7 2daf 2db7 2dbf 2dc7 2dcf 2dd7 2ddf 2e5e-2e7f 2e9a
2ef4-2eff 2fd6-2fef 3000 3040 3097-3098 3100-3104 3130 318f 31e6-31ee 321f a48d-a48f a4c7-a4cf a62c-a63f
a6f8-a6ff a7ce-a7cf a7d2 a7d4 a7dd-a7f1 a82d-a82f a83a-a83f a878-a87f a8c6-a8cd a8da-a8df a954-a95e a97d-a97f
a9ce a9da-a9dd a9ff aa37-aa3f aa4e-aa4f aa5a-aa5b aac3-aada aaf7-ab00 ab07-ab08 ab0f-ab10 ab17-ab1f ab27 ab2f
ab6c-ab6f abee-abef abfa-abff d7a4-d7af d7c7-d7ca d7fc-f8ff fa6e-fa6f fada-faff fb07-fb12 fb18-fb1c fb37 fb3d
fb3f fb42 fb45 fbc3-fbd2 fd90-fd91 fdc8-fdce fdd0-fdef fe1a-fe1f fe53 fe67 fe6c-fe6f fe75 fefd-ff00 ffbf-ffc1
ffc8-ffc9 ffd0-ffd1 ffd8-ffd9 ffdd-ffdf ffe7 ffef-fff8 fffe-ffff
`;

/** The escaped code units as inclusive ranges, in order. */
export const escapedRanges: readonly (readonly [number, number])[] =
  escapedUnits
    .trim()
    .split(/\s+/)
    .map((range) => {
      const [from = "", to = from] = range.split("-");
      return [parseInt(from, 16), parseInt(to, 16)] as const;
    });

const short = new Map([
  ['"', '\\"'],
  ["\\", "\\\\"],
  ["\b", "\\b"],
  ["\t", "\\t"],
  ["\n", "\\n"],
  ["\f", "\\f"],
  ["\r", "\\r"],
]);

function isEscaped(unit: number): boolean {
  let low = 0;
  let high = escapedRanges.length - 1;
  while (low <= high) {
    const middle = (low + high) >> 1;
    const [from, to] = escapedRanges[middle]!;
    if (unit < from) {
      high = middle - 1;
    } else if (unit > to) {
      low = middle + 1;
    } else {
      return true;
    }
  }
  return false;
}

function writeString(value: string): string {
  let written = '"';
  for (let i = 0; i < value.length; i++) {
    const unit = value.charCodeAt(i);
    const char = value.charAt(i);
    written += !isEscaped(unit)
      ? char
      : (short.get(char) ??
        `\\u${unit.toString(16).toUpperCase().padStart(4, "0")}`);
  }
  return `${written}"`;
}

function write(value: Json, indent: string): string {
  const inner = `${indent}  `;
  if (typeof value === "string") {
    return writeString(value);
  }
  if (Array.isArray(value)) {
    const items = (value as readonly Json[]).map(
      (item) => inner + write(item, inner),
    );
    return items.length === 0 ? "[]" : `[\n${items.join(",\n")}\n${indent}]`;
  }
  if (value instanceof Map) {
    const items = Array.from(
      value as JsonObject,
      ([key, item]) => `${inner}${writeString(key)}: ${write(item, inner)}`,
    );
    return items.length === 0 ? "{}" : `{\n${items.join(",\n")}\n${indent}}`;
  }
  return String(value);
}

/** The file's text: two space indent, `\n` line ends, one trailing newline. */
export function writeJson(document: JsonObject): string {
  return `${write(document, "")}\n`;
}
