import { serveR2Object } from "../../lib/r2-image.ts";

export interface Env {
  ROOTFS_BUCKET: R2Bucket;
  ROOTFS_PREFIX?: string;
  ANDROID_IMAGE_PREFIX?: string;
}

export const onRequestGet: PagesFunction<Env> = async (context) => {
  return handleRequest(context);
};

export const onRequestHead: PagesFunction<Env> = async (context) => {
  return handleRequest(context);
};

function handleRequest(context: EventContext<Env, string, unknown>): Promise<Response> {
  if (context.env.ANDROID_IMAGE_PREFIX) return Promise.resolve(new Response("Not Found", { status: 404 }));
  const pathParam = context.params.path;
  const pathSegments = Array.isArray(pathParam)
    ? pathParam
    : typeof pathParam === "string" && pathParam.length > 0
      ? [pathParam]
      : [];
  const objectPrefix = (context.env.ROOTFS_PREFIX ?? "rootfs").replace(/^\/+|\/+$/g, "");
  return serveR2Object(context.env.ROOTFS_BUCKET, context.request,
                       [objectPrefix, ...pathSegments].join("/"));
}
