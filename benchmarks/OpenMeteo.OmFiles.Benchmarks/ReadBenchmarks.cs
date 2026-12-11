using BenchmarkDotNet.Attributes;
using OpenMeteo.OmFiles;

namespace OpenMeteo.OmFiles.Benchmarks;

/// <summary>
/// Decoding speed with the file already in memory, so only CPU work is measured.
/// Always runs on the CAMS Europe test fixture (420 x 700). Set OM_BENCH_DATA to a folder holding
/// gfs025.om (any data_spatial/ncep_gfs025/... file, 721 x 1440) to add a global grid.
/// </summary>
[MemoryDiagnoser]
public class ReadBenchmarks
{
    private OmVariable _variable = null!;
    private ulong[] _dims = null!;

    public static IEnumerable<string> Files()
    {
        yield return "cams_europe:ozone";
        var dir = Environment.GetEnvironmentVariable("OM_BENCH_DATA");
        if (dir is not null && File.Exists(Path.Combine(dir, "gfs025.om")))
        {
            yield return "gfs025:temperature_850hPa";
            yield return "gfs025:wind_gusts_10m";
        }
    }

    [ParamsSource(nameof(Files))]
    public string Input { get; set; } = "";

    [GlobalSetup]
    public async Task Setup()
    {
        var (file, variable) = (Input.Split(':')[0], Input.Split(':')[1]);
        var path = file == "cams_europe"
            ? Path.Combine(AppContext.BaseDirectory, "TestData", "cams_europe_2026-12-03T0000.om")
            : Path.Combine(Environment.GetEnvironmentVariable("OM_BENCH_DATA")!, file + ".om");
        var reader = await OmFileReader.OpenAsync(new OmMemoryBackend(await File.ReadAllBytesAsync(path)));
        _variable = await reader.Root.GetChildAsync(variable) ?? throw new InvalidOperationException($"{variable} not in {file}");
        _dims = _variable.Dimensions;
    }

    /// <summary>Every value of the grid.</summary>
    [Benchmark] public Task<float[]> FullGrid() => _variable.ReadAsync([0, 0], _dims);

    /// <summary>50 x 50 region not aligned to the 32 x 32 chunks: 9 chunks, partial copies.</summary>
    [Benchmark] public Task<float[]> Region50() => _variable.ReadAsync([300, 500], [50, 50]);

    /// <summary>A single value: one chunk decoded.</summary>
    [Benchmark] public Task<float[]> SinglePoint() => _variable.ReadAsync([210, 350], [1, 1]);
}
