# open-meteo-omfiles-dotnet

A pure C# reader for [Open-Meteo](https://open-meteo.com) OM files, the chunked, compressed format behind the
Open-Meteo API and its [open-data bucket on AWS](https://github.com/open-meteo/open-data). No native dependencies.

Files can be read from disk, from memory, or straight from S3 with HTTP range requests. Only the chunks a read
touches are fetched, so one location's time series from a 400 MB file costs a few KB.

> **Status: experimental.**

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

## What is supported

- v3 files (spatial files, `data_spatial/...`) and legacy v1/v2 files (time series, `data/...`).
- Float arrays compressed with `PFOR_DELTA2D_INT16`, the compression used by every Open-Meteo file sampled so far.
  Other compression types throw `NotSupportedException`.
- Scalar attributes (`ReadScalar<T>()`, `ReadString()`).
- Backends: `OmLocalFileBackend`, `OmMemoryBackend`, `OmHttpBackend`, or your own `IOmFileBackend`.

## Correctness and performance

The decoder is a C# translation of the upstream [om-file-format](https://github.com/open-meteo/om-file-format)
C library. During development it was checked bit-for-bit against that library on ~337 million values from v3 spatial
files and a legacy v2 file. The tests pin golden checksums recorded from those verified regions, using a 1.5 MB
CAMS Europe file committed under `tests/OpenMeteo.OmFiles.Tests/TestData`.

Compared with the C library called from .NET (BenchmarkDotNet, file in memory, one thread, .NET 10, x64 with AVX2):

| Read | C library | This reader |
|---|---|---|
| Whole 721 x 1440 GFS grid | 1.47–1.69 ms | 2.05–2.06 ms (1.2–1.4x slower) |
| 50 x 50 region, not chunk-aligned | 7.8–8.5 µs | 6.2–6.3 µs |
| One location's time series (legacy file) | 2.2 µs | 1.2–1.3 µs |

Over the network, S3 latency (tens of ms) dwarfs decode time.

```powershell
dotnet run -c Release --project benchmarks/OpenMeteo.OmFiles.Benchmarks -- --filter *
dotnet run -c Release --project benchmarks/OpenMeteo.OmFiles.Benchmarks -- inspect path\to\file.om
```

Set `OM_BENCH_DATA` to a folder holding `gfs025.om` (any `data_spatial/ncep_gfs025/...` file) to benchmark a global grid too.

## Tests

```powershell
dotnet test tests/OpenMeteo.OmFiles.Tests --filter "TestCategory!=Integration"   # fixture only, no network
dotnet test tests/OpenMeteo.OmFiles.Tests                                        # plus live files from the bucket
```

## Licence

GPL-2.0: the decoder is derived from om-file-format (including its TurboPFor code), which is GPL-2.0. See
[THIRD-PARTY-NOTICES.md](src/OpenMeteo.OmFiles/THIRD-PARTY-NOTICES.md). OM data from Open-Meteo is licensed
separately under CC BY 4.0; the test fixture is Open-Meteo data.
