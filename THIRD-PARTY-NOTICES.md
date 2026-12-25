# Software by others

This repository contains no source code of other projects. The build downloads these packages from nuget.org, and
a published build contains them: the built files, the container image, and the Homebrew package, which installs the
built files.

| Package | Licence |
|---|---|
| Npgsql | PostgreSQL licence |
| YamlDotNet | MIT |
| SkiaSharp | MIT |
| SkiaSharp.NativeAssets.Linux.NoDependencies and macOS, with the graphics library Skia inside (the Win32 package is restored but never shipped) | MIT for the package. Skia is BSD-3-Clause. The libraries linked into it are listed with their full texts in `THIRD-PARTY-NOTICES.txt` of the package: among them FreeType, libpng, zlib, libjpeg-turbo (with code of the Independent JPEG Group), Expat, ICU, HarfBuzz, libwebp and ANGLE, each under its own licence. FreeType is used under the FreeType License (version 2.14.3 in SkiaSharp 4.159.0, see `NOTICE`), not under its GPL option |
| System.IO.Hashing, Microsoft.Extensions.* | MIT |
| The .NET runtime (Microsoft.NETCore.App) and the ASP.NET Core runtime (Microsoft.AspNetCore.App), inside every built archive | MIT, © .NET Foundation and Contributors. Their own `THIRD-PARTY-NOTICES.TXT` lists further components (for example zlib-ng, brotli, Unicode data) with their licences |

The container image does not hold the .NET runtime in its own files: it comes from the base image
`mcr.microsoft.com/dotnet/aspnet`, with its text in `/usr/share/dotnet`, together with the Ubuntu packages of that image
and their `copyright` files in `/usr/share/doc`.

**Where the texts are.** A built archive holds, in the folder `licenses/`, the `LICENSE` and `THIRD-PARTY-NOTICES`
files of every package and runtime pack that it contains, one folder for each. The container image holds the same for
the packages in `/app/licenses/`. `packaging/collect-licenses.sh` copies them from the packages that were published,
so a package that is updated brings its own text. Npgsql and YamlDotNet put no text in their packages, so the
repository holds theirs in `packaging/licenses/`, in a file named for the package and its version
(`Npgsql-10.0.4.txt`). The script stops when the published version has no such file. Then read the licence of the new
version, and rename the file (same text) or replace it (new text).

## The PROJ library

`native/proj` builds a library of its own, `libmapvolt_proj`, from the sources of PROJ and SQLite, which it downloads
from their projects. Versions up to 0.1.0-alpha.5 of Mapvolt do not contain it. A build that has the file
`libmapvolt_proj.so` or `libmapvolt_proj.dylib` beside `mapvolt.dll` contains all of this:

| Part | Licence |
|---|---|
| PROJ 9.9.1 | MIT. Parts under Apache-2.0 (Dropbox, B. Savric, A5 contributors, S2 Geometry), BSD-3-Clause (Ecere Corporation), MIT (N. Lohmann and others, C. Karney, gl-matrix), the permission notice of LRUCache11 (S. Mohapatra), the notice of the California Institute of Technology, and GPL-3.0-or-later with the Bison exception (generated parser files) |
| SQLite 3.55.0 | Public domain |
| libstdc++ and libgcc of GCC 10, on Linux only | GPL-3.0-or-later with the GCC Runtime Library Exception 3.1 |
| EPSG Geodetic Parameter Dataset 13.108, in `proj.db` | Owned by IOGP. EPSG Terms of Use, which forbid distribution of the data for profit; clause 6.3 says when it may be part of a commercial product |
| Esri Projection Engine database, ArcGIS Pro 3.6, in `proj.db` | Apache-2.0, © Esri. Converted by PROJ |
| IGNF registry 3.1.0 of 24 May 2019, in `proj.db` | Licence Ouverte / Open Licence, © IGN France. Converted by PROJ |
| Nordic Transformations 1.0.w, in `proj.db` | CC BY 4.0, Nordic Geodetic Commission (NKG) and its members. Converted by PROJ |
| IAU 2015 coordinate systems, in `proj.db` | From the report of the IAU Working Group, https://doi.org/10.1007/s10569-017-9805-5. Compiled by PROJ |

The texts and the sources are in `packaging/licenses/proj-9.9.1/`. A release archive or image with the
library holds them in `licenses/PROJ-9.9.1/`.

## Tools of the tests

The tests use further tools, which are installed by whoever runs them and are never part of a build:
xunit.v3, csharpier, and the packages in the lock files of `tests/clients`.

## Data and design

| Item | Source and licence |
|---|---|
| `demo/data/istanbul.sql.gz` | A changed extract of OpenStreetMap, by way of Geofabrik. © OpenStreetMap contributors, Open Database License 1.0, see `demo/data/README.md` |
| The name in `assets/logo.svg` and `assets/logo-dark.svg` | Set in Familjen Grotesk Bold, © 2021 The Familjen Grotesk Project Authors, SIL Open Font License 1.1, and turned into outlines. The font is not part of this repository |
