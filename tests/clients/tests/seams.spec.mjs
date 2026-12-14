// No visible line where tiles meet. A real client draws the area as tiles of 256 pixels; one GetMap of the whole
// area, straight from the server, is the reference. The view is centred on a tile corner, so that the screen and
// the reference show exactly the same box. The numbers are written to the report of the test.
//
// The server draws in cells on one grid for all pictures, so a shape looks the same in each of them (specification,
// section 6). The corner of the reference does not lie on that grid, which is what makes this a test.
import { oneEach } from "./clients.mjs";
import { expect, openPage, referenceMap, resolution, screenshot, settled, test, tileCorner } from "./fixtures.mjs";
import { compare } from "../scripts/picture.mjs";

const z = 18;
const size = 640;
const [cx, cy] = tileCorner(z, 3600512, 4800512);
const edges = [64, 320, 576]; // the tile edges inside the view, in pixels
const inBand = (i) => edges.some((e) => i >= e - 2 && i < e + 2);

// Layers by kind of shape. Parcels are polygons with an outline, roads are lines with a casing, stops are symbols.
const layers = [
  { layers: "parcels", what: "polygons with an outline" },
  { layers: "roads", what: "lines with a casing" },
  { layers: "stops", what: "point symbols" },
];

async function measure(page, world, client, names) {
  await openPage(page, world, client.page, { ...client.params, layers: names, z, x: cx, y: cy, w: size, h: size, transparent: "false" });
  await settled(page);
  const screen = await screenshot(page);
  const half = (size / 2) * resolution(z);
  const reference = await referenceMap(world, { layers: names, bbox: [cx - half, cy - half, cx + half, cy + half], width: size, height: size });
  const diff = compare(screen, reference);

  // Where do the differing pixels lie? "Band": two pixels on each side of a tile edge, 3.7 % of the picture.
  const bandColumns = diff.columns.reduce((n, c, x) => n + (inBand(x) ? c : 0), 0);
  const bandRows = diff.rows.reduce((n, c, y) => n + (inBand(y) ? c : 0), 0);
  const share = diff.above2 ? Math.min(1, (bandColumns + bandRows) / diff.above2) : 0;
  let strongAtEdge = 0;
  for (let y = 0; y < size; y++)
    for (let x = 0; x < size; x++) {
      if (!inBand(x) && !inBand(y)) continue;
      const i = (y * size + x) * 4;
      const d = Math.max(...[0, 1, 2].map((c) => Math.abs(screen.data[i + c] - reference.data[i + c])));
      if (d > 64) strongAtEdge++;
    }
  const text =
    `max difference ${diff.max} of 255, mean ${diff.mean.toFixed(4)}, ${diff.above2} pixels above 2, ` +
    `${diff.above16} above 16 (of ${size * size}); ${(share * 100).toFixed(0)} % of the pixels above 2 lie at a tile edge ` +
    `(the band is 3.7 % of the picture); ${strongAtEdge} pixels at a tile edge differ by more than 64`;
  test.info().annotations.push({ type: "seam", description: text });
  console.log(`${client.id} ${names}: ${text}`);
  return { diff, strongAtEdge, text };
}

for (const client of oneEach) {
  test.describe(client.title, () => {
    for (const { layers: names, what } of layers) {
      // A visible line at a tile edge would show as a strong difference in the band. The measurements show none.
      test(`no strong line at the tile edges: ${names} (${what})`, async ({ page, world }) => {
        const { strongAtEdge, text } = await measure(page, world, client, names);
        expect(strongAtEdge, text).toBe(0);
      });

      // The target of the specification for the whole picture.
      test(`tiles differ from one picture by at most 2 of 255: ${names} (${what})`, async ({ page, world }) => {
        const { diff, text } = await measure(page, world, client, names);
        expect(diff.max, text).toBeLessThanOrEqual(2);
      });
    }
  });
}
