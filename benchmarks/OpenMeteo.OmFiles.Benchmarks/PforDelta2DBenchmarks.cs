using BenchmarkDotNet.Attributes;
using OpenMeteo.OmFiles;

namespace OpenMeteo.OmFiles.Benchmarks;

/// <summary>
/// Decoding speed of PFOR_DELTA2D floats (scaled to 32-bit integers), with the file already in memory. Runs on the small
/// synthetic test file, so compare the results with earlier ones of the same case, not with <see cref="ReadBenchmarks"/>.
/// </summary>
[MemoryDiagnoser]
public class PforDelta2DBenchmarks
{
    private OmVariable _series = null!;
    private OmVariable _grid = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "pfor_delta2d.om");
        var file = await OmFileReader.OpenAsync(new OmMemoryBackend(await File.ReadAllBytesAsync(path)));
        _series = await file.Root.GetChildAsync("series") ?? throw new InvalidOperationException("series not in file");
        _grid = await file.Root.GetChildAsync("grid") ?? throw new InvalidOperationException("grid not in file");
    }

    /// <summary>All 1 x 3000 values, in chunks of one row, so without the row filter.</summary>
    [Benchmark] public Task<float[]> SingleRowChunks() => _series.ReadAsync();

    /// <summary>All 30 x 25 values, in chunks of up to 20 x 20: includes the row filter and partial blocks.</summary>
    [Benchmark] public Task<float[]> MultiRowChunks() => _grid.ReadAsync();
}
