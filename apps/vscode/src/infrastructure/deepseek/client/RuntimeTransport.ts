import { request } from "node:http";
import { getuid } from "node:process";
import { Readable } from "node:stream";

const prefix = "ydsa-runtime:";

export function runtimeCredential(origin: string): string {
  return prefix + origin;
}

export function isRuntimeCredential(value: string): boolean {
  return value.startsWith(prefix);
}

// Keep the stream cancellable after response headers arrive. Never retry via direct fetch.
export async function runtimeFetch(url: URL, credential: string, init: RequestInit): Promise<Response> {
  if (!getuid || process.platform !== "linux" || credential !== runtimeCredential(url.origin)) {
    throw new Error("The provider credential belongs to another origin or runtime.");
  }
  const input = new Request(url, init);
  const body = input.body ? Buffer.from(await input.arrayBuffer()) : undefined;
  return new Promise((resolve, reject) => {
    const req = request({
      socketPath: `/run/user/${getuid!()}/ycrasy-agent.sock`,
      path: "/api/provider",
      method: input.method,
      signal: input.signal,
      headers: {
        "X-YcraSy-Client": "extension",
        "X-YcraSy-Target": url.href,
        ...(body ? {
          "Content-Type": init.body instanceof FormData ? input.headers.get("content-type")! : "application/json",
          "Content-Length": body.length,
        } : {}),
      },
    }, (res) => {
      const headers = new Headers();
      for (const name of ["content-type", "retry-after"]) {
        const value = res.headers[name];
        if (typeof value === "string") headers.set(name, value);
      }
      const status = res.statusCode ?? 502;
      const empty = status === 204 || status === 205 || status === 304;
      if (empty) res.resume();
      resolve(new Response(empty ? null : Readable.toWeb(res) as ReadableStream<Uint8Array>, { status, headers }));
    });
    req.on("error", reject);
    req.end(body);
  });
}
