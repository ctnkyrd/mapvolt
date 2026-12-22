// QGIS (PyQGIS without a screen, in a container) as a WFS 2.0.0 client of Mapvolt. By hand, not in CI: the image is
// x86-64 only and runs emulated on an ARM machine.
//
//   MAPVOLT_TEST_DB=... node docker/qgis-wfs.mjs
//
// The test makes the schema mapvolt_qgis in the test database (container mapvolt-testdb) and drops it again. Expected
// keys and counts come from PostgreSQL (scripts/postgres.mjs), never from the server. The image is the one of
// docker/qgis.mjs, pinned by digest, and is never pulled here.
import { copyFileSync, mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { spawnSync } from "node:child_process";
import { query } from "../scripts/postgres.mjs";
import { clientsDir, startServer } from "../scripts/server.mjs";
import { run, startRecorded } from "./common.mjs";

const IMAGE = "qgis/qgis@sha256:fa5380b2abae8e43937d73294f27066f969738aab6c3adf34b7953f67cebecf6";
const PLATFORM = "linux/amd64";
const document = path.join(clientsDir, "documents", "wfs-qgis.yaml");
if (spawnSync("docker", ["image", "inspect", IMAGE], { stdio: "ignore" }).status !== 0) {
  console.error(`The image is not here, and this test never pulls it:\n  docker pull --platform ${PLATFORM} ${IMAGE}`);
  process.exit(2);
}

const results = [];
const check = (name, ok, detail = "") => {
  results.push({ name, ok });
  console.log(`${ok ? "ok  " : "FAIL"} ${name}${ok ? "" : `: ${detail}`}`);
};
const sorted = (list) => [...list].map(String).sort();
const same = (a, b) => JSON.stringify(sorted(a)) === JSON.stringify(sorted(b));

const work = mkdtempSync(path.join(tmpdir(), "mapvolt-qgis-wfs-"));
copyFileSync(path.join(path.dirname(fileURLToPath(import.meta.url)), "qgis_wfs.py"), path.join(work, "qgis_wfs.py"));

// The tables of this test. 50,000 points of the seed with a category (every seventh has none), and a table with the
// column types that a client may not know.
query(`
drop schema if exists mapvolt_qgis cascade;
create schema mapvolt_qgis;
create table mapvolt_qgis.points as
  select id, case when id % 7 = 0 then null else (array['a','b','c','d','e'])[1 + id % 5] end as category, geom
  from mapvolt_acceptance.many_points;
alter table mapvolt_qgis.points add primary key (id);
create index on mapvolt_qgis.points using gist (geom);
create table mapvolt_qgis.odd (id int primary key, span interval, raw bytea, amount numeric(12,2), nm name, "1 bad name" text,
  geom geometry(Point, 3857));
insert into mapvolt_qgis.odd values
  (1, interval '1 day 02:30:00', '\\xdeadbeef', 1234.50, 'alpha', 'one', ST_SetSRID(ST_MakePoint(3600100, 4800100), 3857)),
  (2, null, null, null, null, null, ST_SetSRID(ST_MakePoint(3600200, 4800200), 3857));
analyze mapvolt_qgis.points, mapvolt_qgis.odd;`);

let up, down;
try {
  up = await startRecorded(path.join(work, "up.jsonl"), { document });
  // A database that cannot be reached: the connection of the document goes to a closed port.
  down = await startRecorded(path.join(work, "down.jsonl"), { document, env: { MAPVOLT_TEST_DB: "Host=127.0.0.1;Port=1;Username=postgres;Database=mapvolt_test;Timeout=2" } });
  const container = await run("qgis-wfs", IMAGE, ["python3", "/work/qgis_wfs.py"], {
    platform: PLATFORM,
    entrypoint: "",
    volumes: [`${work}:/work`],
    env: { POINTS: up.base, ODD: up.base, DOWN: down.base, QT_QPA_PLATFORM: "offscreen" },
    timeout: 1_200_000,
  });
  const line = container.stdout.split("\n").find((l) => l.startsWith("RESULT "));
  if (!line) throw new Error(`QGIS gave no result:\n${container.stdout}\n${container.stderr.slice(-3000)}`);
  const r = JSON.parse(line.slice(7));
  console.log(`QGIS ${r.qgis}`);
  if (process.env.CLIENTS_SHOW) console.log(JSON.stringify(r, null, 1));
  const asked = (server, layer) =>
    server.requests().filter((q) => /GetFeature/i.test(q.query) && new RegExp(`TYPENAMES=mapvolt:${layer}(&|$)`, "i").test(q.query) && !/COUNT=1(&|$)|RESULTTYPE=hits/i.test(q.query)); // pages of data: not the probe of one feature, not a count
  const start = (q) => Number(/STARTINDEX=(\d+)/i.exec(q.query)?.[1] ?? 0);

  // 48. 50,000 points in pages, every key once.
  const ids = (await query("select id from mapvolt_qgis.points order by 1")).map((row) => row[0]);
  check("QGIS opens the layer of 50,000 points", r.points_valid && ids.length === 50000, r.points_error);
  check(`every key arrives once: ${r.points_ids?.length} rows for ${ids.length} in PostgreSQL`, same(r.points_ids ?? [], ids));
  const plain = asked(up, "points").filter((q) => !/FILTER=/i.test(q.query));
  const full = new Set(plain.map(start));
  // QGIS asks once more after a full last page (here at 50000) and gets an empty collection: that is not a page of data.
  check(`QGIS read it in 5 pages of 10,000 (STARTINDEX ${[...full].sort((x, y) => x - y)})`, [0, 10000, 20000, 30000, 40000].every((n) => full.has(n)) && [...full].every((n) => n % 10000 === 0 && n <= 50000) && plain.every((q) => /COUNT=10000(&|$)/i.test(q.query)));

  // 48, second part. One category off: the filter that QGIS writes from the style, sent as FILTER.
  const rest = (await query("select id from mapvolt_qgis.points where category in ('a','b','d','e') order by 1")).map((row) => row[0]);
  check("the filter of the style names the four categories that are on and not 'c'", /category/.test(r.points_filter ?? "") && /'a'.*'b'.*'d'.*'e'/.test(r.points_filter) && !/'c'/.test(r.points_filter), r.points_filter);
  const filtered = asked(up, "points").filter((q) => /FILTER=/i.test(q.query));
  const text = decodeURIComponent(filtered[0]?.query.match(/FILTER=([^&]*)/i)?.[1] ?? "");
  check("QGIS sent that filter as FILTER, with the four values and not 'c'", ["a", "b", "d", "e"].every((v) => text.includes(`<fes:Literal>${v}</fes:Literal>`)) && !text.includes("<fes:Literal>c</fes:Literal>"), text);
  check(`with one category off the ${rest.length} rows of PostgreSQL arrive, each once (${r.points_filtered_ids?.length} rows)`, same(r.points_filtered_ids ?? [], rest));

  // 48b. The columns of the table keep their list: all six arrive, in the order of the table, the name that is no name
  // in XML written as XML writes it (_x0031__x0020_bad_x0020_name).
  const encode = (name) => [...name].map((c, i) => ((i === 0 ? /[\p{L}_]/u : /[\p{L}\p{N}_.-]/u).test(c) ? c : `_x${c.codePointAt(0).toString(16).toUpperCase().padStart(4, "0")}_`)).join("");
  const columns = (await query("select column_name from information_schema.columns where table_schema = 'mapvolt_qgis' and table_name = 'odd' and column_name <> 'geom' order by ordinal_position")).map((row) => row[0]);
  check("QGIS opens the table with interval, bytea, numeric, name and a column called '1 bad name'", r.odd_valid, r.odd_error);
  check(`the field list is the one of the table: ${columns.map(encode).join(", ")}`, JSON.stringify((r.odd_fields ?? []).map((f) => f[0])) === JSON.stringify(columns.map(encode)), JSON.stringify(r.odd_fields));
  const types = Object.fromEntries(r.odd_fields ?? []);
  check("types: int, decimal, and string for interval, bytea and name", types.id === "xsd:int" && types.amount === "xsd:decimal" && ["span", "raw", "nm"].every((n) => types[n] === "xsd:string"), JSON.stringify(r.odd_fields));
  const [span] = (await query("set intervalstyle = 'iso_8601'; select span from mapvolt_qgis.odd where id = 1")).at(-1); // the last row: SET prints its tag first
  const [[raw]] = await query("select encode(raw, 'base64') from mapvolt_qgis.odd where id = 1");
  const [[amount, nm, bad]] = await query(`select amount::text, nm::text, "1 bad name" from mapvolt_qgis.odd where id = 1`);
  const one = (r.odd_rows ?? []).find((row) => row.id === "1") ?? {};
  check(`the values of row 1 are the ones of PostgreSQL (${span}, ${raw}, ${amount}, ${nm}, ${bad})`, one.span === span && one.raw === raw && Number(one.amount) === Number(amount) && one.nm === nm && one[encode("1 bad name")] === bad, JSON.stringify(one));
  const two = (r.odd_rows ?? []).find((row) => row.id === "2") ?? {};
  check("row 2 holds only NULLs besides its key, and QGIS shows no value", columns.slice(1).every((c) => two[encode(c)] === null) && (r.odd_rows ?? []).length === 2, JSON.stringify(two));

  // 52. The database cannot be reached: the layer is invalid and the text of the server is in the message log of QGIS.
  const said = (r.log ?? []).filter((m) => m.tag === "WFS").map((m) => m.message).join("\n");
  check("with the database away QGIS cannot open the layer", r.down_valid === false);
  check("our text is in the message log of QGIS (tag WFS)", /Layer points cannot be read now, so its columns are not known\. Its table in source seed cannot be read at the moment\. Try again later/.test(said), said);
  const askedDown = down.requests().filter((q) => /DescribeFeatureType/i.test(q.query)).length;
  console.log(`QGIS asked the schema ${askedDown} times; layer.error() holds ${JSON.stringify(r.down_error)}`);
} finally {
  await up?.stop();
  await down?.stop();
  query("drop schema if exists mapvolt_qgis cascade");
  rmSync(work, { recursive: true, force: true });
}
const failed = results.filter((r) => !r.ok).length;
console.log(`${results.length - failed} of ${results.length} checks passed`);
process.exit(failed ? 1 : 0);
