// The layer appears, in the right place, with north up. A real client draws the table "compass" and the test reads
// the screen: the fill colour must be exactly right a few pixels inside each shape and the background a few pixels
// outside, at two zoom levels. The edges are measured and reported as well.
import { clients } from "./clients.mjs";
import { expect, openPage, screenshot, settled, test } from "./fixtures.mjs";
import { hex, pixel } from "../scripts/picture.mjs";
import { onScreen, shapes } from "./shapes.mjs";

const RED = "#d02010";
const WHITE = "#ffffff";
const view = { cx: 3600128, cy: 4800128, w: 512, h: 512 };

async function check(page, world, client, z, ratio) {
  const { wms } = await openPage(page, world, client.page, { ...client.params, layers: "compass", z, x: view.cx, y: view.cy, w: view.w, h: view.h });
  await settled(page);
  const picture = await screenshot(page);
  expect(picture.width).toBe(view.w * ratio);
  const sizes = wms.filter((r) => r.type?.startsWith("image/")).length;
  expect(sizes, "the client asked for pictures and got them").toBeGreaterThan(0);
  expect(wms.every((r) => r.status === 200 && r.type === "image/png")).toBe(true);

  const margin = 3; // CSS pixels
  // Leaflet rounds the origin of its tiles to whole pixels, which moves a picture by up to half a pixel.
  const tolerance = 0.75;
  const found = {};
  for (const [key, shape] of Object.entries(shapes)) {
    const box = onScreen(shape, { z, ...view });
    const inside = [
      [box.left + margin, box.top + margin],
      [box.right - margin, box.top + margin],
      [box.left + margin, box.bottom - margin],
      [box.right - margin, box.bottom - margin],
      [(box.left + box.right) / 2, (box.top + box.bottom) / 2],
    ];
    const outside = [
      [box.left - margin, (box.top + box.bottom) / 2],
      [box.right + margin, (box.top + box.bottom) / 2],
      [(box.left + box.right) / 2, box.top - margin],
      [(box.left + box.right) / 2, box.bottom + margin],
      [box.left - margin, box.top - margin],
      [box.right + margin, box.bottom + margin],
    ];
    const at = ([x, y]) => hex(pixel(picture, Math.floor(x * ratio), Math.floor(y * ratio)));
    expect(inside.map(at), `inside ${shape.name}, level ${z}`).toEqual(inside.map(() => RED));
    expect(outside.map(at), `outside ${shape.name}, level ${z}`).toEqual(outside.map(() => WHITE));

    // Position and size from the amount of red along the middle row and the middle column (green goes from 255 on
    // white to 32 on the fill), so that pixels at the edge that are only partly covered count by their share.
    const share = (x, y) => (255 - pixel(picture, x, y)[1]) / (255 - 32);
    const middleY = Math.floor(((box.top + box.bottom) / 2) * ratio);
    const middleX = Math.floor(((box.left + box.right) / 2) * ratio);
    const along = (length, valueAt) => {
      let total = 0, moment = 0;
      for (let i = 0; i < length; i++) (total += valueAt(i), (moment += valueAt(i) * (i + 0.5)));
      return { size: total / ratio, centre: moment / total / ratio };
    };
    const row = along(picture.width, (x) => share(x, middleY));
    const column = along(picture.height, (y) => share(middleX, y));
    found[key] = {
      centreX: row.centre - (box.left + box.right) / 2,
      width: row.size - (box.right - box.left),
      centreY: column.centre - (box.top + box.bottom) / 2,
      height: column.size - (box.bottom - box.top),
    };
    // The size is the server's work and must be exact. The position also depends on how the client rounds.
    for (const name of ["width", "height"]) expect(Math.abs(found[key][name]), `${name} of ${shape.name}`).toBeLessThanOrEqual(0.25);
    for (const name of ["centreX", "centreY"]) expect(Math.abs(found[key][name]), `${name} of ${shape.name}`).toBeLessThanOrEqual(tolerance);
  }
  // North is up: the 40 x 40 square lies above the 60 x 30 rectangle and to its left.
  const a = onScreen(shapes.northWest, { z, ...view }), b = onScreen(shapes.southEast, { z, ...view });
  expect(a.bottom).toBeLessThan(b.top);
  expect(a.right).toBeLessThan(b.left);
  const worst = Math.max(...Object.values(found).flatMap((o) => Object.values(o).map(Math.abs)));
  test.info().annotations.push({ type: "edge offset", description: `level ${z}: worst deviation of position or size of a shape: ${worst.toFixed(2)} CSS px (${JSON.stringify(found, (k, v) => (typeof v === "number" ? Math.round(v * 100) / 100 : v))})` });
  return found;
}

for (const client of clients.filter((c) => !c.ratio2only)) {
  test.describe(client.title, () => {
    for (const z of [18, 16]) {
      test(`shapes lie at the computed pixels at level ${z}`, async ({ page, world }) => {
        await check(page, world, client, z, 1);
      });
    }
  });
}

test.describe("pixel ratio 2", () => {
  test.use({ deviceScaleFactor: 2 });
  for (const client of clients.filter((c) => c.params.version === "1.3.0")) {
    test(`${client.title}: shapes lie at the computed pixels at level 18`, async ({ page, world }) => {
      await check(page, world, client, 18, 2);
    });
  }
});
