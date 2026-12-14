// A small web server for the test pages: the folder pages/ at "/" and the installed packages at "/node_modules/".
// Nothing is fetched from the internet. Each instance has its own origin (its own port), so a second instance
// stands for a page on an origin that the Mapvolt server does not allow.
import { createReadStream, existsSync, statSync } from "node:fs";
import http from "node:http";
import path from "node:path";
import { clientsDir } from "./server.mjs";

const types = {
  ".html": "text/html; charset=utf-8",
  ".js": "text/javascript; charset=utf-8",
  ".mjs": "text/javascript; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".json": "application/json",
  ".png": "image/png",
  ".svg": "image/svg+xml",
  ".map": "application/json",
};

export function modulesDir() {
  return process.env.CLIENTS_NODE_MODULES ?? path.join(clientsDir, "node_modules");
}

/** @returns {Promise<{origin: string, port: number, close: () => Promise<void>}>} */
export function startStatic() {
  const server = http.createServer((request, response) => {
    const pathname = decodeURIComponent(new URL(request.url, "http://x").pathname);
    const [root, relative] = pathname.startsWith("/node_modules/")
      ? [modulesDir(), pathname.slice("/node_modules/".length)]
      : [path.join(clientsDir, "pages"), pathname.slice(1)];
    const file = path.resolve(root, relative);
    if (!file.startsWith(path.resolve(root) + path.sep) || !existsSync(file) || !statSync(file).isFile()) {
      response.writeHead(404, { "Content-Type": "text/plain" }).end("not found");
      return;
    }
    response.writeHead(200, {
      "Content-Type": types[path.extname(file)] ?? "application/octet-stream",
      "Cache-Control": "no-store",
    });
    createReadStream(file).pipe(response);
  });
  return new Promise((resolve) =>
    server.listen(0, "127.0.0.1", () => {
      const { port } = server.address();
      resolve({
        origin: `http://127.0.0.1:${port}`,
        port,
        close: () => new Promise((done) => (server.closeAllConnections(), server.close(done))),
      });
    }),
  );
}
