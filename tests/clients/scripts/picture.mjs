// Reads PNG files (8 bit, not interlaced: what Mapvolt and Chromium write) and compares pictures.
// Written here so that the tests need no package for it.
import { inflateSync } from "node:zlib";

/** @returns {{width: number, height: number, data: Uint8Array}} RGBA, 4 bytes per pixel. */
export function decodePng(buffer) {
  const bytes = Buffer.from(buffer);
  if (bytes.readUInt32BE(0) !== 0x89504e47) throw new Error("Not a PNG file");
  let width = 0, height = 0, depth = 0, colour = 0, interlace = 0;
  let palette = null, transparency = null;
  const parts = [];
  for (let at = 8; at < bytes.length; ) {
    const length = bytes.readUInt32BE(at);
    const type = bytes.toString("latin1", at + 4, at + 8);
    const body = bytes.subarray(at + 8, at + 8 + length);
    if (type === "IHDR") {
      width = body.readUInt32BE(0);
      height = body.readUInt32BE(4);
      depth = body[8];
      colour = body[9];
      interlace = body[12];
    } else if (type === "PLTE") palette = body;
    else if (type === "tRNS") transparency = body;
    else if (type === "IDAT") parts.push(body);
    else if (type === "IEND") break;
    at += 12 + length;
  }
  if (depth !== 8 || interlace !== 0) throw new Error(`Unsupported PNG: ${depth} bit, interlace ${interlace}`);
  const channels = { 0: 1, 2: 3, 3: 1, 4: 2, 6: 4 }[colour];
  const stride = width * channels;
  const raw = inflateSync(Buffer.concat(parts));
  const rows = Buffer.alloc(stride * height);
  for (let y = 0; y < height; y++) {
    const filter = raw[y * (stride + 1)];
    const line = raw.subarray(y * (stride + 1) + 1, (y + 1) * (stride + 1));
    for (let x = 0; x < stride; x++) {
      const left = x >= channels ? rows[y * stride + x - channels] : 0;
      const up = y > 0 ? rows[(y - 1) * stride + x] : 0;
      const upLeft = y > 0 && x >= channels ? rows[(y - 1) * stride + x - channels] : 0;
      let predicted = 0;
      if (filter === 1) predicted = left;
      else if (filter === 2) predicted = up;
      else if (filter === 3) predicted = (left + up) >> 1;
      else if (filter === 4) {
        const p = left + up - upLeft;
        const pa = Math.abs(p - left), pb = Math.abs(p - up), pc = Math.abs(p - upLeft);
        predicted = pa <= pb && pa <= pc ? left : pb <= pc ? up : upLeft;
      }
      rows[y * stride + x] = (line[x] + predicted) & 255;
    }
  }
  const data = new Uint8Array(width * height * 4);
  for (let i = 0; i < width * height; i++) {
    const s = i * channels;
    let r, g, b, a = 255;
    if (colour === 0) r = g = b = rows[s];
    else if (colour === 2) [r, g, b] = [rows[s], rows[s + 1], rows[s + 2]];
    else if (colour === 3) {
      const k = rows[s];
      [r, g, b] = [palette[k * 3], palette[k * 3 + 1], palette[k * 3 + 2]];
      a = transparency && k < transparency.length ? transparency[k] : 255;
    } else if (colour === 4) [r, g, b, a] = [rows[s], rows[s], rows[s], rows[s + 1]];
    else [r, g, b, a] = [rows[s], rows[s + 1], rows[s + 2], rows[s + 3]];
    data.set([r, g, b, a], i * 4);
  }
  return { width, height, data };
}

/** Puts the picture over an opaque background, as a page does. Returns a picture with alpha 255 everywhere. */
export function overWhite(picture) {
  const data = new Uint8Array(picture.data);
  for (let i = 0; i < data.length; i += 4) {
    const a = data[i + 3] / 255;
    for (let c = 0; c < 3; c++) data[i + c] = Math.round(data[i + c] * a + 255 * (1 - a));
    data[i + 3] = 255;
  }
  return { width: picture.width, height: picture.height, data };
}

export function pixel(picture, x, y) {
  const at = (y * picture.width + x) * 4;
  return [...picture.data.subarray(at, at + 3)];
}

export const hex = ([r, g, b]) => "#" + [r, g, b].map((v) => v.toString(16).padStart(2, "0")).join("");

export function fromHex(text) {
  return [1, 3, 5].map((i) => parseInt(text.slice(i, i + 2), 16));
}

/**
 * Compares two pictures of the same size.
 * @returns {{max: number, mean: number, above2: number, above16: number, worst: {x: number, y: number} | null,
 *            columns: number[], rows: number[]}} differences in levels of 255 (the largest of the three channels);
 *            columns[x] and rows[y] hold the number of pixels with a difference above 2 in that column or row.
 */
export function compare(a, b) {
  if (a.width !== b.width || a.height !== b.height) {
    throw new Error(`Sizes differ: ${a.width}x${a.height} and ${b.width}x${b.height}`);
  }
  let max = 0, sum = 0, above2 = 0, above16 = 0, worst = null;
  const columns = new Array(a.width).fill(0);
  const rows = new Array(a.height).fill(0);
  for (let y = 0; y < a.height; y++) {
    for (let x = 0; x < a.width; x++) {
      const i = (y * a.width + x) * 4;
      const d = Math.max(
        Math.abs(a.data[i] - b.data[i]),
        Math.abs(a.data[i + 1] - b.data[i + 1]),
        Math.abs(a.data[i + 2] - b.data[i + 2]),
      );
      sum += d;
      if (d > max) ((max = d), (worst = { x, y }));
      if (d > 2) (above2++, columns[x]++, rows[y]++);
      if (d > 16) above16++;
    }
  }
  return { max, mean: sum / (a.width * a.height), above2, above16, worst, columns, rows };
}

/** Cuts a part out of a picture. */
export function crop(picture, left, top, width, height) {
  const data = new Uint8Array(width * height * 4);
  for (let y = 0; y < height; y++) {
    const from = ((top + y) * picture.width + left) * 4;
    data.set(picture.data.subarray(from, from + width * 4), y * width * 4);
  }
  return { width, height, data };
}

/** Scales a picture down by an integer factor by averaging (to compare a screen of pixel ratio 2 with a 1:1 picture). */
export function shrink(picture, factor) {
  const width = Math.floor(picture.width / factor), height = Math.floor(picture.height / factor);
  const data = new Uint8Array(width * height * 4);
  for (let y = 0; y < height; y++)
    for (let x = 0; x < width; x++)
      for (let c = 0; c < 4; c++) {
        let sum = 0;
        for (let dy = 0; dy < factor; dy++)
          for (let dx = 0; dx < factor; dx++) sum += picture.data[(((y * factor + dy) * picture.width) + x * factor + dx) * 4 + c];
        data[(y * width + x) * 4 + c] = Math.round(sum / (factor * factor));
      }
  return { width, height, data };
}
