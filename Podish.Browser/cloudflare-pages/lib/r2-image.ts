const IMMUTABLE_CACHE_CONTROL = "public, max-age=31536000, immutable";
const IMAGE_CACHE_CONTROL = "public, max-age=60, s-maxage=300";

export async function serveR2Object(bucket: R2Bucket, request: Request, objectKey: string): Promise<Response> {
  const headOnly = request.method === "HEAD";
  const objectHead = await bucket.head(objectKey);
  if (!objectHead) {
    return new Response("Not Found", {
      status: 404,
      headers: buildBaseHeaders(cacheControlForKey(objectKey)),
    });
  }

  const rangeRequest = parseRangeHeader(request.headers.get("Range"), objectHead.size);
  if (rangeRequest === "invalid") {
    return new Response("Invalid Range", {
      status: 416,
      headers: {
        ...buildObjectHeaders(objectKey, objectHead),
        "Content-Range": `bytes */${objectHead.size}`,
      },
    });
  }

  const getOptions = rangeRequest && rangeRequest.type !== "full"
    ? { range: toR2Range(rangeRequest) }
    : undefined;
  // HEAD only needs object metadata, not a second R2 GET of a large TAR.
  const objectBody = headOnly ? objectHead : await bucket.get(objectKey, getOptions);
  if (!objectBody) {
    return new Response("Not Found", {
      status: 404,
      headers: buildBaseHeaders(cacheControlForKey(objectKey)),
    });
  }

  const headers = buildObjectHeaders(objectKey, objectBody);
  if (rangeRequest && rangeRequest.type !== "full") {
    headers["Content-Range"] = `bytes ${rangeRequest.start}-${rangeRequest.end}/${objectHead.size}`;
    headers["Content-Length"] = String(rangeRequest.end - rangeRequest.start + 1);
  } else {
    headers["Content-Length"] = String(objectHead.size);
  }

  return new Response(headOnly ? null : (objectBody as R2ObjectBody).body, {
    status: rangeRequest && rangeRequest.type !== "full" ? 206 : 200,
    headers,
  });
}

function buildObjectHeaders(objectKey: string, object: R2Object | R2ObjectBody): Record<string, string> {
  const cacheControl = cacheControlForKey(objectKey);
  const headers = buildBaseHeaders(cacheControl);
  // A gzip pack is an opaque range-addressed representation, NOT an HTTP
  // Content-Encoding. Transparent transformation would invalidate offsets.
  const contentType = (objectKey.endsWith(".gzpack") || objectKey.endsWith(".podish-snapshot"))
    ? "application/octet-stream" : object.httpMetadata?.contentType ?? inferContentType(objectKey);
  if (contentType) {
    headers["Content-Type"] = contentType;
  }
  if (object.httpEtag) {
    headers["ETag"] = object.httpEtag;
  }
  return headers;
}

function buildBaseHeaders(cacheControl: string): Record<string, string> {
  return {
    "Accept-Ranges": "bytes",
    "Cache-Control": cacheControl,
    "Cross-Origin-Resource-Policy": "same-origin",
    "Vary": "Range",
  };
}

function cacheControlForKey(objectKey: string): string {
  if ((objectKey.endsWith(".gzpack") || objectKey.endsWith(".podish-snapshot"))) return IMMUTABLE_CACHE_CONTROL + ", no-transform";
  return objectKey.endsWith("/image.json") || objectKey.endsWith("/image-cache.json")
    ? IMAGE_CACHE_CONTROL : IMMUTABLE_CACHE_CONTROL;
}

type FullRange = { type: "full" };
type BoundedRange = { type: "bounded"; start: number; end: number };
type SuffixRange = { type: "suffix"; suffix: number; start: number; end: number };
type ParsedRange = FullRange | BoundedRange | SuffixRange;

function parseRangeHeader(headerValue: string | null, size: number): ParsedRange | "invalid" | null {
  if (!headerValue) {
    return null;
  }

  const match = /^bytes=(\d*)-(\d*)$/.exec(headerValue.trim());
  if (!match) {
    return "invalid";
  }

  const [, startText, endText] = match;
  if (!startText && !endText) {
    return "invalid";
  }

  if (!startText) {
    const suffix = Number.parseInt(endText, 10);
    if (!Number.isFinite(suffix) || suffix <= 0) {
      return "invalid";
    }
    if (suffix >= size) {
      return { type: "full" };
    }
    return { type: "suffix", suffix, start: size - suffix, end: size - 1 };
  }

  const start = Number.parseInt(startText, 10);
  if (!Number.isFinite(start) || start < 0 || start >= size) {
    return "invalid";
  }

  if (!endText) {
    return { type: "bounded", start, end: size - 1 };
  }

  const end = Number.parseInt(endText, 10);
  if (!Number.isFinite(end) || end < start) {
    return "invalid";
  }

  return {
    type: "bounded",
    start,
    end: Math.min(end, size - 1),
  };
}

function toR2Range(range: BoundedRange | SuffixRange): R2Range {
  if (range.type === "suffix") {
    return { suffix: range.suffix };
  }
  return { offset: range.start, length: range.end - range.start + 1 };
}

function inferContentType(objectKey: string): string | null {
  if (objectKey.endsWith(".json")) {
    return "application/json; charset=utf-8";
  }
  if (objectKey.endsWith(".wasm")) {
    return "application/wasm";
  }
  if (objectKey.endsWith(".mjs") || objectKey.endsWith(".js")) {
    return "text/javascript; charset=utf-8";
  }
  if (objectKey.endsWith(".svg")) {
    return "image/svg+xml";
  }
  if (objectKey.endsWith(".txt")) {
    return "text/plain; charset=utf-8";
  }
  return null;
}
