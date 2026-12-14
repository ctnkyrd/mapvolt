// An error must reach the client as an error. The server answers a wrong request with status 200 and a text
// (the only way the text reaches QGIS). This file checks what a browser client does with that: does it notice,
// does it show a broken layer or an empty one, and can a user read our text. The answer to the last question is
// written to the report, because it is a property of the clients and not of the server.
import { oneEach } from "./clients.mjs";
import { expect, openPage, screenshot, settled, test } from "./fixtures.mjs";
import { hex, pixel } from "../scripts/picture.mjs";

const view = { z: 18, x: 3600128, y: 4800128, w: 512, h: 512 };

async function whiteEverywhere(picture) {
  for (let y = 0; y < picture.height; y += 3)
    for (let x = 0; x < picture.width; x += 3) if (hex(pixel(picture, x, y)) !== "#ffffff") return false;
  return true;
}

async function errorsSeenBy(page, world, client, params) {
  const { wms, failed, consoleLines } = await openPage(page, world, client.page, { ...client.params, ...view, ...params });
  await settled(page);
  const log = await page.evaluate(() => window.pageLog);
  const body = await page.evaluate(() => document.body.innerText);
  const picture = await screenshot(page);
  // Every request that the client sent, whether the browser let the answer through or not.
  const urls = [...wms.map((r) => r.url), ...failed.map((r) => r.url)];
  return { wms, failed, urls, events: log.events, log, consoleLines, body, picture };
}

for (const client of oneEach) {
  test(`${client.title}: an unknown layer is noticed by the client`, async ({ page, world }) => {
    const { urls, failed, events, consoleLines, body, picture } = await errorsSeenBy(page, world, client, { layers: "nosuchlayer" });

    expect(urls.length).toBeGreaterThan(0);
    // The server's answer, asked for without a browser in between.
    for (const url of new Set(urls)) {
      const answer = await fetch(url);
      expect(answer.status).toBe(200);
      expect(answer.headers.get("content-type")).toMatch(/xml/);
      expect(answer.headers.get("cache-control")).toBe("no-store");
      const text = await answer.text();
      expect(text).toContain('code="LayerNotDefined"');
      expect(text).toContain("nosuchlayer");
    }
    // The client noticed: a library event, in its own words.
    const noticed = events.filter((e) => /tileerror|loaderror|^error/.test(e));
    expect(noticed.length, `events: ${events.join(", ")}`).toBeGreaterThan(0);
    // What a user sees: nothing at all, no broken-image icon, no text.
    expect(await whiteEverywhere(picture), "the map is blank").toBe(true);
    const visible = /nosuchlayer|LayerNotDefined|not a layer of this service/.test(body);
    expect(visible, "our text is not on the page").toBe(false);
    const orb = failed.filter((f) => f.reason === "net::ERR_BLOCKED_BY_ORB").length;
    test.info().annotations.push({
      type: "what the user sees",
      description:
        `blank map; the client reports: ${noticed[0]}; the browser blocked ${orb} of ${urls.length} answers (ERR_BLOCKED_BY_ORB); ` +
        `console: ${JSON.stringify(consoleLines.filter((l) => !/WebGL|GL Driver/.test(l)).slice(0, 2))}; our text on the page: ${visible}`,
    });
  });

  test(`${client.title}: our text can be read by a page of an allowed origin`, async ({ page, world }) => {
    const { urls } = await errorsSeenBy(page, world, client, { layers: "nosuchlayer" });
    const text = await page.evaluate(async (url) => {
      const response = await fetch(url);
      return `${response.status} ${response.headers.get("content-type")} ${await response.text()}`;
    }, urls[0]);
    expect(text).toMatch(/^200 \S*xml.*LayerNotDefined.*Use the names listed by GetCapabilities/s);
  });
}

// The default of Leaflet is JPEG, and Leaflet asks for WMS 1.1.1. Mapvolt offers PNG only.
test("Leaflet 1.9.4 with default options gets an error that names the cure", async ({ page, world }) => {
  const { urls, failed, events, body } = await errorsSeenBy(page, world, { page: "leaflet.html", params: {} }, { layers: "compass" });
  expect(urls.length).toBeGreaterThan(0);
  const query = new URL(urls[0]).searchParams;
  expect(query.get("format")).toBe("image/jpeg");
  expect(query.get("version")).toBe("1.1.1");
  const answer = await fetch(urls[0]);
  expect(answer.status).toBe(200);
  const text = await answer.text();
  expect(text).toContain('code="InvalidFormat"');
  expect(text).toContain("Use FORMAT=image/png");
  expect(events.some((e) => e.startsWith("tileerror"))).toBe(true);
  expect(body).not.toContain("Use FORMAT=image/png");
  test.info().annotations.push({
    type: "what the user sees",
    description: `a blank map; the developer gets tileerror events; the browser blocked the answer (${failed[0]?.reason}); the text is not on the page`,
  });
});
