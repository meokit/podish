import { serveAndroidObject, type AndroidEnv } from "../../../lib/android-image.ts";

export const onRequestGet: PagesFunction<AndroidEnv> = (context) => serveAndroidObject(context, "snapshots");
export const onRequestHead: PagesFunction<AndroidEnv> = (context) => serveAndroidObject(context, "snapshots");
