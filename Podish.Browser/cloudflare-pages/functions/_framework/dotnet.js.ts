// Compatibility URL for old clients and diagnostics. The new worker imports
// a content-addressed loader instead. Serving this alias through a Function
// prevents the zone's default Browser Cache TTL from making it a stale
// static JavaScript asset on the custom domain.
async function loader(context: EventContext<unknown, string, unknown>): Promise<Response> {
  const response = await context.next();
  const headers = new Headers(response.headers);
  headers.set("Cache-Control", "no-store, max-age=0, must-revalidate");
  headers.set("Cross-Origin-Opener-Policy", "same-origin");
  headers.set("Cross-Origin-Embedder-Policy", "require-corp");
  headers.set("Cross-Origin-Resource-Policy", "same-origin");
  return new Response(response.body, {
    status: response.status,
    statusText: response.statusText,
    headers,
  });
}

export const onRequestGet = loader;
export const onRequestHead = loader;
