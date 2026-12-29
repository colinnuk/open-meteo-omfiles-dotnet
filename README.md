# OpenMeteo.OmFiles.dotnet

[![NuGet](https://img.shields.io/nuget/v/OpenMeteo.OmFiles.dotnet.svg?logo=nuget)](https://www.nuget.org/packages/OpenMeteo.OmFiles.dotnet)
[![NuGet downloads](https://img.shields.io/nuget/dt/OpenMeteo.OmFiles.dotnet.svg)](https://www.nuget.org/packages/OpenMeteo.OmFiles.dotnet)
[![CI](https://github.com/colinnuk/open-meteo-omfiles-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/colinnuk/open-meteo-omfiles-dotnet/actions/workflows/ci.yml)
[![License: GPL-2.0](https://img.shields.io/badge/license-GPL--2.0-blue.svg)](https://github.com/colinnuk/open-meteo-omfiles-dotnet/blob/main/LICENSE)

A pure C# reader for [Open-Meteo](https://open-meteo.com) OM files, the chunked, compressed format behind the
Open-Meteo API and its [open-data bucket on AWS](https://github.com/open-meteo/open-data). No native dependencies.

Files can be read from disk, from memory, or straight from S3 with HTTP range requests. Only the chunks a read
touches are fetched, so one location's time series from a 400 MB file costs a few KB.

This is a .NET port of the reader in the reference implementation,
[open-meteo/om-file-format](https://github.com/open-meteo/om-file-format), which defines the format and ships the
official C, Swift, Python and Rust libraries. See [Reference implementation](#reference-implementation) below.

> **Status: experimental.** The API may change before 1.0.

## Installation

The package is on NuGet as [OpenMeteo.OmFiles.dotnet](https://www.nuget.org/packages/OpenMeteo.OmFiles.dotnet):

```powershell
dotnet add package OpenMeteo.OmFiles.dotnet
```

It targets .NET 10 and is AOT-compatible.

## Quick start

```csharp
using OpenMeteo.OmFiles;

// Legacy time-series file: 4,148,639 locations x 253 hours.
using var series = await OmFileReader.OpenUrlAsync(
    new Uri("https://openmeteo.s3.amazonaws.com/data/dwd_icon/temperature_2m/chunk_1850.om"));
float[] temperature = await series.Root.ReadAsync([2_000_000, 0], [1, 253]);

// Spatial file (v3): one variable per child, each with attributes such as "unit".
using var grid = await OmFileReader.OpenFileAsync("2026-12-03T0000.om");
var pm10 = await grid.Root.GetChildAsync("pm10");
string unit = (await pm10!.GetChildAsync("unit"))!.ReadString();   // "μg/m³"
float[] block = await pm10.ReadAsync([100, 200], [50, 50]);         // rows 100..149, columns 200..249
```

`ReadAsync(offset, count)` returns a row-major array (last dimension fastest) of shape `count`. Missing values are `NaN`.

## API overview

| Type | Purpose |
|---|---|
| `OmFileReader` | Opens a file: `OpenFileAsync(path)`, `OpenUrlAsync(uri, httpClient?)`, or `OpenAsync(backend)`. Exposes the `Root` variable. |
| `OmVariable` | A node in the file's tree. `Name`, `DataType`, `Dimensions`, `Chunks`, `ChildCount`; `GetChildAsync(index or name)`; `ReadAsync(...)` for arrays; `ReadScalar<T>()` and `ReadString()` for attributes. |
| `IOmFileBackend` | Where the bytes come from. Built in: `OmLocalFileBackend`, `OmMemoryBackend`, `OmHttpBackend`. Implement it for anything else (blob storage, a cache, ...). |
| `OmFileException` | Thrown for malformed or truncated files. |

## What is supported

- v3 files (spatial files, `data_spatial/...`) and legacy v1/v2 files (time series, `data/...`).
- Float arrays compressed with any of these. `ReadAsync` works the same for all of them:
  - `PFOR_DELTA2D_INT16`: values scaled to 16-bit integers, as in most of Open-Meteo's files.
  - `PFOR_DELTA2D`: values scaled to 32-bit integers, for those that can exceed the 16-bit range. CAMS PM10 (`pm10`, Europe
    and Global) has used it since December 2026.
  - `FPX_XOR2D`: lossless floats, returned bit for bit as they were written. The ICON global grid's coordinates use it.
- Other compression types, and arrays of other data types (including doubles), throw `NotSupportedException`.
- Scalar attributes (`ReadScalar<T>()`, `ReadString()`).
- Reading only. Writing OM files is out of scope; use the reference implementation for that.

## Reference implementation

[open-meteo/om-file-format](https://github.com/open-meteo/om-file-format) is the canonical specification and
implementation of the OM format. This library's decoder (the TurboPFor bit unpacking, delta decoding and chunk
layout logic) is a C# translation of that C code, and its behaviour is checked against it:

- During development the reader was compared bit-for-bit with the C library on ~337 million values from v3 spatial
  files and a legacy v2 file. For `FPX_XOR2D`, that was both arrays of the live ICON coordinates file (5.9 million
  values).
  `PFOR_DELTA2D` was compared in the same way with omfiles 1.2.0, the official Python library, on two whole live PM10
  arrays: one from CAMS Europe and one from CAMS Global (699,900 values in total).
- The tests pin golden checksums recorded from those verified regions, using a 1.5 MB CAMS Europe file committed under
  [`tests/OpenMeteo.OmFiles.Tests/TestData`](https://github.com/colinnuk/open-meteo-omfiles-dotnet/tree/main/tests/OpenMeteo.OmFiles.Tests/TestData).
  `PFOR_DELTA2D` has no golden checksum: its tests use a synthetic file written by omfiles, and streams written by hand.

If you find a file this library reads differently from om-file-format, please
[open an issue](https://github.com/colinnuk/open-meteo-omfiles-dotnet/issues); the reference implementation is
treated as correct.

## Performance

Compared with the C library called from .NET (BenchmarkDotNet, file in memory, one thread, .NET 10, x64 with AVX2):

| Read | C library | This reader |
|---|---|---|
| Whole 721 x 1440 GFS grid | 1.47–1.69 ms | 2.05–2.06 ms (1.2–1.4x slower) |
| 50 x 50 region, not chunk-aligned | 7.8–8.5 µs | 6.2–6.3 µs |
| One location's time series (legacy file) | 2.2 µs | 1.2–1.3 µs |

Over the network, S3 latency (tens of ms) dwarfs decode time. The decoder has SIMD paths for x64 (SSE2) and arm64
(AdvSimd) with a scalar fallback.

## Building from source

```powershell
dotnet build -c Release
dotnet test tests/OpenMeteo.OmFiles.Tests --filter "TestCategory!=Integration"   # fixture only, no network
dotnet test tests/OpenMeteo.OmFiles.Tests                                        # plus live files from the bucket
```

Benchmarks and a file inspector:

```powershell
dotnet run -c Release --project benchmarks/OpenMeteo.OmFiles.Benchmarks -- --filter *
dotnet run -c Release --project benchmarks/OpenMeteo.OmFiles.Benchmarks -- inspect path\to\file.om
```

Set `OM_BENCH_DATA` to a folder holding `gfs025.om` (any `data_spatial/ncep_gfs025/...` file) to benchmark a global grid too.

### Releasing

Releases are cut by running the **Package, create new release and push to NuGet** workflow
([`package-push-nuget.yml`](https://github.com/colinnuk/open-meteo-omfiles-dotnet/blob/main/.github/workflows/package-push-nuget.yml))
from the Actions tab, choosing `patch`, `minor` or `major`:

- **On `main`** it bumps the latest `x.y.z` release tag by that part, builds and tests, creates a
  [GitHub release](https://github.com/colinnuk/open-meteo-omfiles-dotnet/releases) for the new version (with generated
  notes and the `.nupkg`/`.snupkg` attached), and publishes it to
  [nuget.org](https://www.nuget.org/packages/OpenMeteo.OmFiles.dotnet).
- **On any other branch** it publishes a prerelease such as `0.2.0-my-branch.42` to nuget.org and creates no tag or release.

Publishing uses NuGet trusted publishing, so no API key is stored in the repository. The regular CI build packs the
package as a check and attaches it to the run, but never publishes it.

## Licence

GPL-2.0: the decoder is derived from [om-file-format](https://github.com/open-meteo/om-file-format) (including its
TurboPFor code), which is GPL-2.0. See
[THIRD-PARTY-NOTICES.md](https://github.com/colinnuk/open-meteo-omfiles-dotnet/blob/main/src/OpenMeteo.OmFiles/THIRD-PARTY-NOTICES.md).
OM data from Open-Meteo is licensed separately under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/); the
test file `cams_europe_2026-12-03T0000.om` is Open-Meteo data. The `fpx_xor2d_*.om` and `pfor_delta2d.om` test files
are synthetic and hold no Open-Meteo data.

## Related

- [open-meteo/om-file-format](https://github.com/open-meteo/om-file-format): the format specification and reference libraries.
- [open-meteo/open-data](https://github.com/open-meteo/open-data): the public bucket of OM files on AWS.
- [Open-Meteo](https://open-meteo.com): the weather API built on these files.
