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

The tests use further tools, which are installed by whoever runs them and are never part of a build:
xunit.v3, csharpier, and the packages in the lock files of `tests/clients`.

## Data and design

| Item | Source and licence |
|---|---|
| `demo/data/istanbul.sql.gz` | A changed extract of OpenStreetMap, by way of Geofabrik. © OpenStreetMap contributors, Open Database License 1.0, see `demo/data/README.md` |
| The name in `assets/logo.svg` and `assets/logo-dark.svg` | Set in Familjen Grotesk Bold, © 2021 The Familjen Grotesk Project Authors, SIL Open Font License 1.1, and turned into outlines. The font is not part of this repository |
