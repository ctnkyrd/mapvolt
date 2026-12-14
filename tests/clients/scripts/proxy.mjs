// A recording proxy between a client and a Mapvolt server, for clients that cannot be run in a browser (GDAL, QGIS).
// It forwards every request unchanged, with its Host header, and writes one JSON line per request to a file:
// method, path, query as sent, and the headers of the client. The server builds the addresses in its Capabilities from
// the Host header, so later requests of the client come back to this proxy.
//
//   node scripts/proxy.mjs --target http://127.0.0.1:8080 --log requests.jsonl [--listen 127.0.0.1] [--port 0]
//
// Prints the address it listens on, and runs until it is stopped.
import { appendFileSync } from "node:fs";
import http from "node:http";
import path from "node:path";

/**
 * @param {{target: string, log: string, host?: string, port?: number}} options
 * @returns {Promise<{url: string, port: number, close: () => Promise<void>}>}
 */
export function startProxy({ target, log, host = "127.0.0.1", port = 0 }) {
  const to = new URL(target);
  const proxy = http.createServer((request, response) => {
    const url = new URL(request.url, "http://x");
    appendFileSync(
      log,
      JSON.stringify({ method: request.method, path: url.pathname, query: url.search.slice(1), headers: request.headers }) + "\n",
    );
    const upstream = http.request(
      { host: to.hostname, port: to.port, method: request.method, path: request.url, headers: request.headers },
      (answer) => {
        response.writeHead(answer.statusCode, answer.headers);
        answer.pipe(response);
      },
    );
    upstream.on("error", () => response.writeHead(502).end());
    response.on("close", () => upstream.destroy());
    request.pipe(upstream);
  });
  return new Promise((resolve) =>
    proxy.listen(port, host, () => {
      const bound = proxy.address().port;
      resolve({
        url: `http://${host}:${bound}`,
        port: bound,
        close: () => new Promise((done) => (proxy.closeAllConnections(), proxy.close(done))),
      });
    }),
  );
}

if (process.argv[1] && new URL(import.meta.url).pathname === path.resolve(process.argv[1])) {
  const arg = (name, fallback) => (process.argv.includes(name) ? process.argv[process.argv.indexOf(name) + 1] : fallback);
  const proxy = await startProxy({ target: arg("--target"), log: arg("--log"), host: arg("--listen", "127.0.0.1"), port: Number(arg("--port", 0)) });
  console.log(proxy.url);
}
