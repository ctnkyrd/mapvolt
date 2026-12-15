// Expected values for the WFS tests come from PostgreSQL itself, never from the server under test.
// The test database runs in the container mapvolt-testdb (tests/database/Dockerfile), so `psql` runs inside it.
// MAPVOLT_TEST_DB_CONTAINER names another container.
import { spawnSync } from "node:child_process";

/** Runs one query and returns the rows as arrays of strings (psql unaligned, tuples only, separator "|"). */
export function query(sql) {
  const container = process.env.MAPVOLT_TEST_DB_CONTAINER ?? "mapvolt-testdb";
  const run = spawnSync(
    "docker",
    ["exec", container, "psql", "--username", "postgres", "--dbname", "mapvolt_test", "--no-psqlrc", "--set", "ON_ERROR_STOP=1", "--tuples-only", "--no-align", "--field-separator", "|", "--command", sql],
    { encoding: "utf8" },
  );
  if (run.status !== 0) throw new Error(`psql in ${container} failed: ${run.stderr}`);
  return run.stdout.split("\n").filter(Boolean).map((line) => line.split("|"));
}

/** The keys of a table as strings, in order. */
export const keys = (table, column) => query(`select ${column} from ${table} order by 1`).map((row) => row[0]);
