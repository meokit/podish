import { serveR2Object } from "./r2-image.ts";

export interface AndroidEnv {
  ROOTFS_BUCKET: R2Bucket;
  ANDROID_IMAGE_PREFIX?: string;
}

export function serveAndroidObject(
  context: EventContext<AndroidEnv, string, unknown>, group: "blobs" | "indexes" | "packs" | "snapshots",
): Promise<Response> | Response {
  const prefix = context.env.ANDROID_IMAGE_PREFIX;
  if (!prefix) return new Response("Not Found", { status: 404 });
  const raw = context.params.path;
  const name = Array.isArray(raw) && raw.length === 1 ? raw[0] : typeof raw === "string" ? raw : "";
  const pattern = group === "blobs" ? /^[0-9a-f]{64}\.tar$/ :
    group === "packs" ? /^[0-9a-f]{64}\.gzpack$/ :
    group === "snapshots" ? /^[0-9a-f]{64}\.podish-snapshot$/ : /^[0-9a-f]{64}\.index\.json$/;
  if (!pattern.test(name)) return new Response("Not Found", { status: 404 });
  return serveR2Object(context.env.ROOTFS_BUCKET, context.request, `${prefix}/${group}/${name}`);
}
