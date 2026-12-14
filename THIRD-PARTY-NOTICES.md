# Software by others

This repository contains no source code of other projects. The build downloads these packages from nuget.org, and
a published build contains them.

| Package | Licence |
|---|---|
| Npgsql | PostgreSQL licence |
| YamlDotNet | MIT |
| SkiaSharp | MIT |
| SkiaSharp.NativeAssets.Linux.NoDependencies, macOS and Win32, with the graphics library Skia inside | MIT and BSD-3-Clause. The libraries linked into it, such as FreeType, libpng, libjpeg-turbo and libwebp, are listed with their full texts in `THIRD-PARTY-NOTICES.txt` of the Linux package |
| System.IO.Hashing, Microsoft.Extensions.* | MIT |

The container image also contains the ASP.NET Core runtime (MIT) and the Ubuntu packages of its base image.

**Open until the first release:** an image that is published must carry the full licence texts of everything
above. Today no image is published.

The tests use further tools, which are installed by whoever runs them and are never part of a build:
xunit.v3, csharpier, and the packages in the lock files of `tests/clients`.

## Data and design

| Item | Source and licence |
|---|---|
| `demo/data/istanbul.sql.gz` | A changed extract of OpenStreetMap, by way of Geofabrik. © OpenStreetMap contributors, Open Database License 1.0, see `demo/data/README.md` |
| The name in `assets/logo.svg` and `assets/logo-dark.svg` | Set in Familjen Grotesk Bold, © 2021 The Familjen Grotesk Project Authors, SIL Open Font License 1.1, and turned into outlines. The font is not part of this repository |
