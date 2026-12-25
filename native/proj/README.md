# Our PROJ library

Mapvolt loads PROJ from one file, `libmapvolt_proj`, with `proj.db` and SQLite inside. It has no network code, reads no
data files and needs only the C library (on macOS also the C++ library). **It has not been built yet.**

`Proj.props` pins the inputs and `exports.txt` lists the visible functions. By hand, on a machine of the same kind:
`fetch.sh sources`, then `build.sh osx-arm64 sources out`, then `check.sh osx-arm64 out`. Linux needs Docker.

## Where the pinned values come from

All were read on 22 December 2026, those of PROJ again on 23 December. No file was downloaded, so **none is confirmed against the file itself yet**.
The first run does that, and it stops at the first difference.

| Value | Read from | Confirmed by the first run |
|---|---|---|
| PROJ, SHA-256 | The release page of PROJ on GitHub. GitHub computed it, the project publishes only an MD5 | Same bytes from osgeo.org and GitHub, only files of the git tag |
| PROJ, commit | The tag 9.9.1 on GitHub. The tag has no verified signature | Git checks the content |
| SQLite, SHA3-256 | sqlite.org/download.html | The checksum |
| SQLite, SHA-256 | The formula `sqlite.rb` of Homebrew, for the same address | The checksum, so two places name the same file |
| Build images, digests | The registry quay.io, tag 2026.12.19-1 | Docker checks the digest, nobody has read the image |

The compiler, CMake and SDK of macOS come from the runner and are not pinned. The summary of the run lists them.

## A new build

1. Change `Proj.props`. The same version of PROJ gets a higher `MapvoltProjBuild`. A published file is never replaced.
   A new version of PROJ needs its own folder `packaging/licenses/proj-<version>/`. `copyright.sh <unpacked PROJ>`
   prints its `COPYRIGHT.txt`. `copyright.sh --origins <unpacked PROJ>` lists the lines that name another project or licence:
   read them and the new files, and bring `COMPONENTS.txt` up to date.
2. Start the workflow "Native PROJ" on `main` without `publish` and read the summary.
3. Start it with `publish`. It builds again, so read the summary of this run before the approval. The last job waits for the owner, then publishes a pre-release `native-proj-<version>-<build>`.
4. Pin the four checksums in a pull request that links the run.
