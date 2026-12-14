// Where the shapes of the table "compass" (tests/database/seed.sql) must appear on the screen, computed by hand
// from their coordinates in EPSG:3857 metres. The numbers do not come from any library.
import { resolution } from "./fixtures.mjs";

// Corners as written in seed.sql: [west, south, east, north].
export const shapes = {
  northWest: { box: [3600040, 4800200, 3600080, 4800240], name: "the square in the north-west (40 x 40 m)" },
  southEast: { box: [3600160, 4800030, 3600220, 4800060], name: "the rectangle in the south-east (60 x 30 m)" },
};

/** The box of a shape in CSS pixels of a map element of w x h pixels that is centred on (cx, cy) at level z. */
export function onScreen(shape, { z, cx, cy, w, h }) {
  const res = resolution(z);
  const [west, south, east, north] = shape.box;
  return {
    left: w / 2 + (west - cx) / res,
    right: w / 2 + (east - cx) / res,
    top: h / 2 - (north - cy) / res,
    bottom: h / 2 - (south - cy) / res,
  };
}
