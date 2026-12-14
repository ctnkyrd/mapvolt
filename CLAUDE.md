# Mapvolt

Mapvolt is an open source (Apache 2.0) map server in .NET 10. It reads PostGIS and serves maps and features over WMS and WFS. Goals: one command to install, fast without tuning, predictable under load, configuration that is planned, versioned and reversible.

## Read first

- `design/high-level-design.md`: architecture, decisions D1 to D10, work packages.
- `design/v0.1-specification.md`: configuration keys, contracts of `Core`, geometry cases, memory rules.

The design decides. If a change contradicts it, stop and say which decision it contradicts. Do not work around it.

## Commands

```
dotnet build
dotnet test
MAPVOLT_TIMING=1 dotnet test --project tests/Mapvolt.Config.Tests -c Release --filter-trait "Category=Timing"
```

The last one checks time limits. It runs alone and in Release; the normal run skips it.

Every other command is added here by the change that creates it.

## Modules

| Module | May use | Must not use |
|---|---|---|
| `Mapvolt.Core` | .NET base library | everything else |
| `Mapvolt.Engine` | Core | Npgsql, Skia, PROJ, ASP.NET |
| `Mapvolt.Sources.PostGis` | Core, Npgsql | Skia, NetTopologySuite |
| `Mapvolt.Projection` | Core, PROJ | |
| `Mapvolt.Render` | Core, Skia | Npgsql |
| `Mapvolt.Overviews` | Core | Npgsql |
| `Mapvolt.Config` | Core, YamlDotNet | |
| `Mapvolt.Protocols.*` | Core, Engine, ASP.NET | SQL, Skia |
| `Mapvolt.Host` | all | |

An architecture test enforces this table. `System.IO.Hashing` counts as part of the base library.

## Rules for code

- Nullable reference types are on and warnings are errors.
- No static mutable state.
- No object per feature on the map path. Geometry stays in flat pooled arrays.
- CPU work for a request runs only while it holds a CPU slot. Waiting for the database never holds one.
- No request runs an unbounded query. Every limit has a default, is visible in `plan`, and appears in its error text.
- Never return a partial map or a shortened page as if it were complete.
- Every generated SQL statement is stored as a text file and compared in tests.
- Everything that reads foreign input has a fuzz test.

## Rules for changes

- One work package changes one module. A change to `Core` is its own pull request.
- Acceptance tests come first, in their own change. The implementing change does not edit them.
- At most 500 changed lines per pull request.
- A performance claim needs a measurement from the harness. Never loosen a budget, limit, gate or reference image to make a test pass.

Ask before you change any of these: `Core`, the configuration document, reference images, budgets and gates, the measurement harness, SQL text, `unsafe` or native calls, and before you add a dependency.

## Never commit

- Passwords, tokens, connection strings with credentials, certificates.
- Personal data, local paths, names of customers or private projects.
- Downloaded data sets. Test data is a small extract with its source and licence beside it.
- Code copied from other projects. Reading them is fine, copying is not.

## Writing

Everything in the repository is in English: code, comments, documents, file names. Plain words, short sentences, no em dashes. Numbers in documents carry a mark: **[measured]**, **[computed]**, **[estimate]** or **[target]**.
