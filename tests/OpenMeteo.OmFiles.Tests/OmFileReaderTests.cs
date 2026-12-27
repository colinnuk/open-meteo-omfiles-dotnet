using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace OpenMeteo.OmFiles.Tests;

/// <summary>
/// Golden values: SHA-256 (first 16 hex chars) of the decoded float bits. They were recorded from regions where this
/// reader was checked bit-for-bit against the upstream om-file-format C library, so a change in any decoded value fails.
/// </summary>
internal static class Golden
{
    public static string Hash(float[] values) =>
        Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(values.AsSpan())))[..16];

    /// <summary>CAMS Europe spatial file (v3), 420 x 700 grid, 32 x 32 chunks: (whole array, 37 x 37 block at [140, 233]).</summary>
    public static readonly Dictionary<string, (string Full, string Block)> CamsEurope = new()
    {
        ["pm10"] = ("8316E3A74134930B", "B3C6D163B8285FF7"),
        ["pm2_5"] = ("1FDCD9091D387CCB", "428BD16CF46B8412"),
        ["dust"] = ("7404C52FD191C52A", "D6AEB08392EA0F7B"),
        ["carbon_monoxide"] = ("9F6682D15B862A78", "35A7A41E92737FC9"),
        ["nitrogen_dioxide"] = ("E9535CF170C3EE3C", "22C8BA5553160B22"),
        ["ammonia"] = ("54FD5888A8AD7607", "BD08E0E74A5450FA"),
        ["ozone"] = ("987C3170353FA809", "15E178B919E8C4C5"),
        ["sulphur_dioxide"] = ("0D754A926BDC933F", "0BB116BD5B980272"),
        ["alder_pollen"] = ("291E5B439C91A744", "D6AEB08392EA0F7B"),
        ["birch_pollen"] = ("291E5B439C91A744", "D6AEB08392EA0F7B"),
        ["grass_pollen"] = ("546D606DD1BDA2DA", "D6AEB08392EA0F7B"),
        ["mugwort_pollen"] = ("8BAE4A8DA58CBBA8", "D6AEB08392EA0F7B"),
        ["olive_pollen"] = ("291E5B439C91A744", "D6AEB08392EA0F7B"),
        ["ragweed_pollen"] = ("291E5B439C91A744", "D6AEB08392EA0F7B"),
        ["formaldehyde"] = ("A5901BABDDF09D85", "55DD2254C313FC74"),
        ["glyoxal"] = ("7F1CE4CCABA4273C", "719D4FE0FA20ECE5"),
        ["non_methane_volatile_organic_compounds"] = ("D0B6B59071543354", "50655BB547994B87"),
        ["pm10_wildfires"] = ("2E1B5FD2547AFF55", "D6AEB08392EA0F7B"),
        ["peroxyacyl_nitrates"] = ("72125C824A6EE526", "9F2E77F65A079898"),
        ["secondary_inorganic_aerosol"] = ("B364D6E787F18197", "AC43BA07EF619BB1"),
        ["residential_elementary_carbon"] = ("12BC5D1D9F4EBCEF", "86CD744D49637632"),
        ["total_elementary_carbon"] = ("52F3D59195316678", "8C7748A401695FD3"),
        ["pm2_5_total_organic_matter"] = ("0DAD3CE4B5565578", "F1EA1421B27AA837"),
        ["sea_salt_aerosol"] = ("DED5E64D76666FD0", "D118E4A877694EB3"),
        ["nitrogen_monoxide"] = ("D08BEED623C44496", "9F961E8BC1D54797"),
    };

    /// <summary>Legacy v2 ICON temperature file, rows 4800..4811 (one 12 x 253 chunk).</summary>
    public const string LegacyRows4800 = "3D88A1383D5AF4EA";

    /// <summary>ICON global coordinates (v3, lossless FPX_XOR2D), whole arrays. Recorded after both matched omfiles 1.2.0 bit for bit.</summary>
    public static readonly Dictionary<string, string> IconCoordinates = new()
    {
        ["lat"] = "4726471398BAC46B",
        ["lon"] = "43E72C5A96041179",
    };
}

[TestClass]
public class FixtureTests
{
    private static readonly string CamsEuropeFile = Path.Combine(AppContext.BaseDirectory, "TestData", "cams_europe_2026-12-03T0000.om");

    [TestMethod]
    public async Task V3File_EveryArrayMatchesGoldenValues()
    {
        using var file = await OmFileReader.OpenFileAsync(CamsEuropeFile);
        var seen = new HashSet<string>();
        for (var i = 0; i < file.Root.ChildCount; i++)
        {
            var v = await file.Root.GetChildAsync(i);
            if (v.DataType != OmDataType.FloatArray) continue;
            Assert.IsTrue(Golden.CamsEurope.TryGetValue(v.Name, out var expected), $"unexpected variable {v.Name}");
            CollectionAssert.AreEqual(new ulong[] { 420, 700 }, v.Dimensions);
            CollectionAssert.AreEqual(new ulong[] { 32, 32 }, v.Chunks);

            Assert.AreEqual(expected.Full, Golden.Hash(await v.ReadAsync()), v.Name);
            Assert.AreEqual(expected.Block, Golden.Hash(await v.ReadAsync([140, 233], [37, 37])), v.Name + " block");
            seen.Add(v.Name);
        }
        CollectionAssert.AreEquivalent(Golden.CamsEurope.Keys.ToList(), seen.ToList());
    }

    [TestMethod]
    public async Task V3File_ReadsAttributes()
    {
        using var file = await OmFileReader.OpenFileAsync(CamsEuropeFile);
        var pm10 = await file.Root.GetChildAsync("pm10");
        Assert.IsNotNull(pm10);
        Assert.AreEqual(OmDataType.FloatArray, pm10.DataType);
        Assert.AreEqual(10f, pm10.ScaleFactor);

        var unit = await pm10.GetChildAsync("unit");
        Assert.IsNotNull(unit);
        Assert.AreEqual("μg/m³", unit.ReadString());
        Assert.ThrowsExactly<OmFileException>(() => unit.ReadScalar<int>());
    }

    [TestMethod]
    public async Task SubBlocks_AgreeWithTheWholeArray()
    {
        using var file = await OmFileReader.OpenFileAsync(CamsEuropeFile);
        var ozone = (await file.Root.GetChildAsync("ozone"))!;
        var all = await ozone.ReadAsync();

        // Single value, a row crossing chunk borders, and a block ending at the grid edge (partial edge chunks).
        foreach (var (offset, count) in new (ulong[], ulong[])[] { ([0, 0], [1, 1]), ([200, 10], [1, 650]), ([400, 680], [20, 20]) })
        {
            var block = await ozone.ReadAsync(offset, count);
            for (var y = 0; y < (int)count[0]; y++)
                for (var x = 0; x < (int)count[1]; x++)
                    Assert.AreEqual(all[((int)offset[0] + y) * 700 + (int)offset[1] + x], block[y * (int)count[1] + x]);
        }
    }

    [TestMethod]
    public async Task InvalidRead_Throws()
    {
        using var file = await OmFileReader.OpenFileAsync(CamsEuropeFile);
        var ozone = (await file.Root.GetChildAsync("ozone"))!;
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => ozone.ReadAsync([400, 0], [21, 1]));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => ozone.ReadAsync([0], [1]));
    }

    [TestMethod]
    public async Task NotAnOmFile_Throws()
    {
        using var backend = new OmMemoryBackend(new byte[64]);
        await Assert.ThrowsExactlyAsync<OmFileException>(() => OmFileReader.OpenAsync(backend));
    }
}

/// <summary>Live files from the Open-Meteo open-data bucket, read over HTTP range requests.</summary>
[TestClass]
[TestCategory("Integration")]
public class OpenDataTests
{
    private const string Bucket = "https://openmeteo.s3.amazonaws.com/";
    private static readonly HttpClient Http = new();

    /// <summary>~400 MB legacy (v2) file: 4,148,639 locations x 253 hourly values, chunks of 12 x 253. Historic, so it does not change.</summary>
    private static readonly Uri LegacyV2 = new(Bucket + "data/dwd_icon/temperature_2m/chunk_1850.om");

    /// <summary>18 MB v3 file with the latitude and longitude of every ICON global cell, as lossless floats in chunks of 400.</summary>
    private static readonly Uri IconCoordinates = new(Bucket + "data/dwd_icon_global_native/static/coordinates.om");

    [TestMethod]
    public async Task LegacyV2File_MatchesGoldenValues()
    {
        using var file = await OmFileReader.OpenUrlAsync(LegacyV2, Http);
        CollectionAssert.AreEqual(new ulong[] { 4148639, 253 }, file.Root.Dimensions);
        Assert.AreEqual(Golden.LegacyRows4800, Golden.Hash(await file.Root.ReadAsync([4800, 0], [12, 253])));
    }

    [TestMethod]
    public async Task LegacyV2File_ReadsPointTimeSeries()
    {
        // Only the header, two LUT entries and one chunk are fetched from the 400 MB file.
        using var file = await OmFileReader.OpenUrlAsync(LegacyV2, Http);
        var series = await file.Root.ReadAsync([2_000_000, 0], [1, 253]);

        var valid = series.Where(v => !float.IsNaN(v)).ToArray();
        Assert.IsTrue(valid.Length > 0, "expected some non-NaN temperatures");
        Assert.IsTrue(valid.All(v => v is > -90 and < 60), $"implausible temperatures: {valid.Min()}..{valid.Max()}");
    }

    [TestMethod]
    public async Task IconCoordinates_MatchGoldenValues()
    {
        // The hashes only hold for this upload, and Open-Meteo may replace it.
        const string etag = "\"ceea15079e3bac40a9c85c830c0df4d0-3\"";
        const long size = 18_372_792;
        using var head = await Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, IconCoordinates));
        head.EnsureSuccessStatusCode();
        var (actualEtag, actualSize) = (head.Headers.ETag?.Tag, head.Content.Headers.ContentLength);
        if (actualEtag != etag || actualSize != size)
            Assert.Inconclusive($"{IconCoordinates} was replaced (ETag {actualEtag}, {actualSize} bytes), so its golden hashes need re-verifying against omfiles.");

        using var file = await OmFileReader.OpenUrlAsync(IconCoordinates, Http);
        foreach (var (name, expected) in Golden.IconCoordinates)
        {
            var v = await file.Root.GetChildAsync(name);
            Assert.IsNotNull(v, name);
            CollectionAssert.AreEqual(new ulong[] { 1, 2949120 }, v.Dimensions, name);
            // The default ioSizeMax of 64 KB would take hundreds of requests.
            Assert.AreEqual(expected, Golden.Hash(await v.ReadAsync([0, 0], v.Dimensions, ioSizeMax: 4 << 20)), name);
        }
    }

    [TestMethod]
    public async Task LatestV3SpatialFile_WalksChildrenAndReadsArray()
    {
        // Spatial files rotate, so pick the newest from this month's listing.
        var prefix = $"data_spatial/cams_europe/{DateTime.UtcNow:yyyy/MM}/";
        var xml = await Http.GetStringAsync($"{Bucket}?list-type=2&prefix={prefix}");
        var keys = Regex.Matches(xml, "<Key>([^<]+\\.om)</Key>").Select(m => m.Groups[1].Value).ToList();
        if (keys.Count == 0)
            Assert.Inconclusive($"No spatial files found under {prefix}.");

        using var file = await OmFileReader.OpenUrlAsync(new Uri(Bucket + keys.Max()), Http);
        var pm10 = await file.Root.GetChildAsync("pm10");
        Assert.IsNotNull(pm10);
        var block = await pm10.ReadAsync([100, 100], [10, 10]);
        Assert.AreEqual(100, block.Length);
        Assert.IsTrue(block.Where(v => !float.IsNaN(v)).All(v => v >= 0), "pm10 cannot be negative");
    }
}
