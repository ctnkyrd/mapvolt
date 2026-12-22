// Panning and zooming while requests are still running must leave no broken layer. The server answers slowly
// (300 ms are added to every map request), the page moves the view several times before the first tile arrives, and
// ends on a known view. The result must be the same picture as a clean load of that view, and the server must still
// answer afterwards.
import { oneEach } from "./clients.mjs";
import { expect, openPage, resolution, screenshot, settled, test, tileCorner } from "./fixtures.mjs";
import { compare } from "../scripts/picture.mjs";

const z = 18;
const size = 640;
const [cx, cy] = tileCorner(z, 3600512, 4800512);
const res = resolution(z);
const params = { layers: "parcels,roads", z, x: cx, y: cy, w: size, h: size, transparent: "false" };

for (const client of oneEach) {
  test(`${client.title}: moving the view while tiles load leaves a complete map`, async ({ page, world, browser }) => {
    // The clean picture of the end view, from a second page without delay.
    const clean = await browser.newPage({ viewport: { width: 800, height: 700 } });
    await openPage(clean, world, client.page, { ...client.params, ...params });
    await settled(clean);
    const expected = await screenshot(clean);
    await clean.close();

    await page.route(`${world.mapvolt}/wms*`, async (route) => {
      await new Promise((done) => setTimeout(done, 300));
      await route.continue().catch(() => {}); // the client may have cancelled the request meanwhile
    });
    const { wms, failed } = await openPage(page, world, client.page, { ...client.params, ...params });
    // Moves in map metres, in steps that are not tile sizes, and a zoom out and in, 60 ms apart.
    const moves = [
      [cx + 211 * res, cy - 97 * res, z],
      [cx - 380 * res, cy + 140 * res, z],
      [cx - 380 * res, cy + 140 * res, z - 1],
      [cx + 90 * res, cy + 500 * res, z - 1],
      [cx + 33 * res, cy - 71 * res, z],
      [cx, cy, z],
    ];
    for (const [x, y, level] of moves) {
      await page.waitForTimeout(60);
      await page.evaluate(([mx, my, mz]) => window.setView(mx, my, mz), [x, y, level]);
    }
    await settled(page, 60_000);
    const final = await screenshot(page);
    const diff = compare(final, expected);

    const aborted = failed.filter((f) => f.reason === "net::ERR_ABORTED").length;
    const other = failed.filter((f) => f.reason !== "net::ERR_ABORTED");
    const events = await page.evaluate(() => window.pageLog.events);
    const text = `${wms.length} answers, ${aborted} requests cancelled by the client; difference to a clean load: max ${diff.max}, ${diff.above2} pixels above 2`;
    test.info().annotations.push({ type: "panning", description: text });
    console.log(`${client.id}: ${text}`);

    expect(other, "requests that failed for another reason than a cancel").toEqual([]);
    expect(events.filter((e) => /error/i.test(e)), "errors that the client noticed").toEqual([]);
    expect(wms.every((r) => r.status === 200 && r.type === "image/png"), "every answer is a picture").toBe(true);
    expect(diff.max, text).toBe(0);

    // The server still answers, and the next map is right.
    expect((await fetch(`${world.mapvolt}/health/ready`)).status).toBe(200);
    // Cancelled requests are no errors of the server: since its start its log has no line above the level "info".
    const log = world.serverLog().replace(/^.*?The server is ready\./s, ""); // if missing, all of it counts
    expect(log.split("\n").filter((line) => /\s(warn|fail|crit)\s/.test(line))).toEqual([]);
  });
}
