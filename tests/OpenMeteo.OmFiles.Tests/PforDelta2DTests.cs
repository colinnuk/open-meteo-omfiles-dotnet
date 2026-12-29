using Microsoft.VisualStudio.TestTools.UnitTesting;
using static OpenMeteo.OmFiles.Tests.SyntheticFiles;

namespace OpenMeteo.OmFiles.Tests;

/// <summary>
/// PFOR_DELTA2D float arrays, which are scaled to 32-bit integers. The file is synthetic, written by Open-Meteo's own
/// encoder from formulas that are repeated here (see TestDataScripts/make_pfor_delta2d_file.py), so every expected value
/// is calculated.
/// </summary>
[TestClass]
public class PforDelta2DTests
{
    private const int Missing = int.MaxValue;

    private static readonly string SyntheticFile = Path.Combine(AppContext.BaseDirectory, "TestData", "pfor_delta2d.om");

    [TestMethod]
    [DataRow("series", new ulong[] { 0, 0 }, new ulong[] { 1, 3000 }, DisplayName = "one row per chunk: whole array")]
    [DataRow("series", new ulong[] { 0, 1000 }, new ulong[] { 1, 1100 }, DisplayName = "one row per chunk: across chunk edges")]
    [DataRow("series", new ulong[] { 0, 2999 }, new ulong[] { 1, 1 }, DisplayName = "one row per chunk: last cell")]
    [DataRow("grid", new ulong[] { 0, 0 }, new ulong[] { 30, 25 }, DisplayName = "2-D: whole array")]
    [DataRow("grid", new ulong[] { 15, 12 }, new ulong[] { 10, 11 }, DisplayName = "2-D: across chunk edges")]
    [DataRow("grid", new ulong[] { 18, 17 }, new ulong[] { 12, 8 }, DisplayName = "2-D: up to the array's edges")]
    [DataRow("grid", new ulong[] { 29, 24 }, new ulong[] { 1, 1 }, DisplayName = "2-D: last cell")]
    [DataRow("cube", new ulong[] { 0, 0, 0 }, new ulong[] { 5, 7, 10 }, DisplayName = "3-D with an add offset: whole array")]
    [DataRow("cube", new ulong[] { 1, 2, 3 }, new ulong[] { 3, 3, 6 }, DisplayName = "3-D with an add offset: across chunk edges")]
    [DataRow("cube", new ulong[] { 3, 5, 7 }, new ulong[] { 2, 2, 3 }, DisplayName = "3-D with an add offset: up to the array's edges")]
    [DataRow("cube", new ulong[] { 4, 6, 9 }, new ulong[] { 1, 1, 1 }, DisplayName = "3-D with an add offset: last cell")]
    public async Task SyntheticArray_MatchesTheWrittenValues(string name, ulong[] offset, ulong[] count)
    {
        using var file = await OmFileReader.OpenFileAsync(SyntheticFile);
        var variable = (await file.Root.GetChildAsync(name))!;
        Assert.AreEqual(2, variable.CompressionType);
        AssertSameBits(ExpectedBlock(variable, FormulaOf(name), offset, count), await variable.ReadAsync(offset, count));
    }

    private static Func<int, float> FormulaOf(string name) => name switch
    {
        "series" => cell => ToFloat(Series(cell), scale: 10, add: 0),
        "grid" => cell => ToFloat(Grid(row: cell / 25, column: cell % 25), scale: 10, add: 0),
        "cube" => cell => ToFloat(Cube(cell), scale: 20, add: 100),
        _ => throw new ArgumentException($"No formula for {name}."),
    };

    /// <summary>The float that a stored integer stands for.</summary>
    private static float ToFloat(int stored, float scale, float add) => stored == Missing ? float.NaN : stored / scale - add;

    private static int Series(int cell) => cell switch
    {
        < 1024 => 100 + cell * 37,
        < 2048 => cell % 50 == 0 ? 60000 : cell % 7 * 3 - 10,
        _ => cell % 64 == 0 ? Missing : cell * 7919 % 100003,
    };

    private static int Grid(int row, int column) => (row + column) % 9 == 4 ? Missing : 30000 + row * 977 - column * 1301;

    private static int Cube(int cell)
    {
        var (layer, row, column) = (cell / 70, cell / 10 % 7, cell % 10);
        return cell % 11 == 3 ? Missing : layer * 1000 + row * 100 - column * 7 - 500;
    }
}
