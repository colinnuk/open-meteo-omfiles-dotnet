using BenchmarkDotNet.Attributes;
using OpenMeteo.OmFiles;

namespace OpenMeteo.OmFiles.Benchmarks;

/// <summary>
/// Decoding speed of lossless FPX_XOR2D floats, with the file already in memory. Runs on the small synthetic test
/// files, so compare the results with earlier ones of the same case, not with <see cref="ReadBenchmarks"/>.
/// </summary>
[MemoryDiagnoser]
public class FpxXor2DBenchmarks
{
    private OmVariable _degrees = null!;
    private OmVariable _grid = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        _degrees = (await OpenAsync("fpx_xor2d_1d.om")).Root;
        _grid = await (await OpenAsync("fpx_xor2d_multi_row.om")).Root.GetChildAsync("grid") ?? throw new InvalidOperationException("grid not in file");
    }

    private static async Task<OmFileReader> OpenAsync(string name) =>
        await OmFileReader.OpenAsync(new OmMemoryBackend(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "TestData", name))));

    /// <summary>All 1 x 3000 values, in chunks of one row, so without the row filter.</summary>
    [Benchmark] public Task<float[]> SingleRowChunks() => _degrees.ReadAsync();

    /// <summary>All 30 x 25 values, in chunks of up to 20 x 20: includes the row filter and partial blocks.</summary>
    [Benchmark] public Task<float[]> MultiRowChunks() => _grid.ReadAsync();
}
