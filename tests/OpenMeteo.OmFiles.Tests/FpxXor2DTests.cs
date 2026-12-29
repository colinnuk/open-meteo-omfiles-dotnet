using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace OpenMeteo.OmFiles.Tests;

/// <summary>
/// Lossless FPX_XOR2D float arrays. The files are synthetic, written by Open-Meteo's own encoder from formulas that are
/// repeated here (see TestDataScripts/make_fpx_xor2d_files.py), so every expected value is calculated.
/// </summary>
[TestClass]
public class FpxXor2DTests
{
    private static readonly string OneDimensionalFile = Path.Combine(AppContext.BaseDirectory, "TestData", "fpx_xor2d_1d.om");
    private static readonly string MultiRowFile = Path.Combine(AppContext.BaseDirectory, "TestData", "fpx_xor2d_multi_row.om");

    [TestMethod]
    [DataRow(new ulong[] { 0, 0 }, new ulong[] { 1, 3000 }, DisplayName = "whole array")]
    [DataRow(new ulong[] { 0, 1023 }, new ulong[] { 1, 2 }, DisplayName = "across a chunk edge")]
    [DataRow(new ulong[] { 0, 2999 }, new ulong[] { 1, 1 }, DisplayName = "last cell")]
    public async Task OneDimensional_MatchesTheWrittenValues(ulong[] offset, ulong[] count)
    {
        using var file = await OmFileReader.OpenFileAsync(OneDimensionalFile);
        AssertSameBits(ExpectedBlock(file.Root, Degrees, offset, count), await file.Root.ReadAsync(offset, count));
    }

    [TestMethod]
    [DataRow("grid", new ulong[] { 0, 0 }, new ulong[] { 30, 25 }, DisplayName = "2-D: whole array")]
    [DataRow("grid", new ulong[] { 15, 12 }, new ulong[] { 10, 11 }, DisplayName = "2-D: across chunk edges")]
    [DataRow("grid", new ulong[] { 18, 17 }, new ulong[] { 12, 8 }, DisplayName = "2-D: up to the array's edges")]
    [DataRow("grid", new ulong[] { 29, 24 }, new ulong[] { 1, 1 }, DisplayName = "2-D: last cell")]
    [DataRow("cube", new ulong[] { 0, 0, 0 }, new ulong[] { 5, 7, 10 }, DisplayName = "3-D: whole array")]
    [DataRow("cube", new ulong[] { 1, 2, 3 }, new ulong[] { 3, 3, 6 }, DisplayName = "3-D: across chunk edges")]
    [DataRow("cube", new ulong[] { 3, 5, 7 }, new ulong[] { 2, 2, 3 }, DisplayName = "3-D: up to the array's edges")]
    [DataRow("stripes", new ulong[] { 0, 0 }, new ulong[] { 3, 100 }, DisplayName = "blocks of one repeated value")]
    public async Task SeveralRowsPerChunk_MatchTheWrittenValues(string name, ulong[] offset, ulong[] count)
    {
        using var file = await OmFileReader.OpenFileAsync(MultiRowFile);
        var variable = (await file.Root.GetChildAsync(name))!;
        AssertSameBits(ExpectedBlock(variable, FormulaOf(name), offset, count), await variable.ReadAsync(offset, count));
    }

    [TestMethod]
    [DataRow(0, 1, DisplayName = "a read per chunk")]
    [DataRow(int.MaxValue, int.MaxValue, DisplayName = "everything in one read")]
    public async Task ReadSizeLimits_DoNotChangeTheValues(int ioSizeMerge, int ioSizeMax)
    {
        using var file = await OmFileReader.OpenFileAsync(MultiRowFile);
        var cube = (await file.Root.GetChildAsync("cube"))!;
        ulong[] offset = [1, 2, 3], count = [4, 5, 6];
        AssertSameBits(ExpectedBlock(cube, Cube, offset, count),
            await cube.ReadAsync(offset, count, ioSizeMerge: ioSizeMerge, ioSizeMax: ioSizeMax));
    }

    [TestMethod]
    [DataRow(OmDataType.DoubleArray, 0)]
    [DataRow(OmDataType.DoubleArray, 1)]
    [DataRow(OmDataType.Int16Array, 1)]
    [DataRow(OmDataType.Int32Array, 2)]
    [DataRow(OmDataType.FloatArray, 3)]
    public async Task UnsupportedFormat_ThrowsNamingTheSupportedOnes(OmDataType dataType, int compression)
    {
        // The root variable's header starts with its data type and compression; the file's last 24 bytes say where it is.
        var bytes = await File.ReadAllBytesAsync(OneDimensionalFile);
        var header = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(bytes.Length - 16));
        bytes[header] = (byte)dataType;
        bytes[header + 1] = (byte)compression;

        using var backend = new OmMemoryBackend(bytes);
        using var file = await OmFileReader.OpenAsync(backend);
        Assert.AreEqual(dataType, file.Root.DataType);
        Assert.AreEqual(compression, file.Root.CompressionType);
        var error = await Assert.ThrowsExactlyAsync<NotSupportedException>(() => file.Root.ReadAsync());
        StringAssert.Contains(error.Message, "PFOR_DELTA2D_INT16 (0)");
        StringAssert.Contains(error.Message, "FPX_XOR2D (1)");
        StringAssert.Contains(error.Message, "PFOR_DELTA2D (2)");
    }

    private static float Degrees(int cell) => cell switch
    {
        < 1024 => 48 + cell * 0.001f,
        < 1400 => -114.25f,
        < 2048 => cell % 50 == 0 ? -179.5f : 10.5f + cell % 7 * 0.25f,
        _ => cell % 64 == 0 ? -cell * 0.37f : 1 + cell % 5 * MathF.ScaleB(1, -23),
    };

    private static Func<int, float> FormulaOf(string name) => name switch
    {
        "grid" => cell => 50 + cell / 25 * 0.1f - cell % 25 * 0.07f,
        "cube" => Cube,
        "stripes" => cell => cell / 100 % 2 == 0 && cell % 100 % 2 == 0 ? 0.1f : 0,
        _ => throw new ArgumentException($"No formula for {name}."),
    };

    private static float Cube(int cell)
    {
        if (cell % 11 == 3) return float.NaN;
        if (cell % 13 == 5) return float.PositiveInfinity;
        if (cell % 17 == 7) return float.NegativeInfinity;
        if (cell % 19 == 9) return -0f;
        var (layer, row, column) = (cell / 70, cell / 10 % 7, cell % 10);
        return layer * 100f + row * 10f + column * 0.1f;
    }

    /// <summary>The values of a block, in row-major order, from a formula that takes a cell's row-major index in the whole array.</summary>
    private static float[] ExpectedBlock(OmVariable variable, Func<int, float> valueOf, ulong[] offset, ulong[] count)
    {
        var cells = new List<int> { 0 };
        for (var d = 0; d < count.Length; d++)
        {
            var (size, from, length) = ((int)variable.Dimensions[d], (int)offset[d], (int)count[d]);
            cells = cells.SelectMany(cell => Enumerable.Range(from, length).Select(i => cell * size + i)).ToList();
        }
        return cells.Select(valueOf).ToArray();
    }

    /// <summary>Compares bits, because ordinary comparison hides differences in NaN and -0.</summary>
    private static void AssertSameBits(float[] expected, float[] actual)
    {
        Assert.AreEqual(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
            Assert.AreEqual(BitConverter.SingleToUInt32Bits(expected[i]), BitConverter.SingleToUInt32Bits(actual[i]),
                $"value {i}: expected {expected[i]:R}, got {actual[i]:R}");
    }
}
