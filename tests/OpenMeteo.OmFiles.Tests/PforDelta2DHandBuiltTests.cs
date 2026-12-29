using Microsoft.VisualStudio.TestTools.UnitTesting;
using static OpenMeteo.OmFiles.Tests.HandBuiltFiles;

namespace OpenMeteo.OmFiles.Tests;

/// <summary>
/// PFOR_DELTA2D streams of float arrays written by hand, in files built in memory. Streams are in hexadecimal.
/// <para>
/// A stream is the first value, in 1 to 5 bytes, then blocks of up to 128 differences, each a header byte and the packed
/// differences. The header's top two bits say how they are packed and the other six are their width. A difference d is
/// stored as 2d, or as -2d - 1 if it is negative.
/// </para>
/// </summary>
[TestClass]
public class PforDelta2DHandBuiltTests
{
    private const byte PforDelta2D = 2;

    private static IEnumerable<object[]> ValidStreams =>
    [
        ["first value of 1 byte", "7F", new[] { 127f }],
        ["first value of 2 bytes", "81 02", new[] { 258f }],
        ["first value of 3 bytes", "C1 0203", new[] { 66306f }],
        ["first value of 4 bytes", "E1 020304", new[] { 16909060f }],
        ["first value of 5 bytes", "F0 04030201", new[] { 16909060f }],
        ["negative first value", "F0 FEFFFFFF C2 02", new[] { -2f, -1f, 0f }],
        ["plain", "05 03 8A07", new[] { 5f, 6f, 5f, 8f, 6f }],
        // Adds 2^30, then takes away 2^30 - 1
        ["plain, all 32 bits", "05 20 00000080 FDFFFF7F", new[] { 5f, 1073741824f, 6f }],
        // A full block is interleaved in 4 lanes: 0A is values 0 and 4, 01 is value 1, and 80 is value 127
        ["plain, full block", "0A 02 0A000000 01000000 00000000 00000000 00000000 00000000 00000000 00000080",
            (float[])[10f, 11f, 10f, 10f, 10f, .. Enumerable.Repeat(11f, 123), 12f]],
        ["constant", "03 C2 02", new[] { 3f, 4f, 5f, 6f }],
        ["constant, no bits", "03 C0", new[] { 3f, 3f, 3f }],
        // Adds 2^30 each time, so the values wrap
        ["constant, all 32 bits", "00 E0 00000080", new[] { 0f, 1073741824f, -2147483648f, -1073741824f, 0f }],
        // The same in a full block: the values repeat every four, 32 times over
        ["constant, all 32 bits, full block", "00 E0 00000080",
            (float[])[.. Enumerable.Repeat(new[] { 0f, 1073741824f, -2147483648f, -1073741824f }, 32).SelectMany(v => v), 0f]],
        ["constant, full block and another", "01 C2 02 C1 01", (float[])[.. Enumerable.Range(1, 129).Select(v => (float)v), 128f, 127f]],
        ["bitmap exceptions", "64 82 04 12 95 1A01", new[] { 100f, 101f, 112f, 111f, 111f, 92f }],
        ["bitmap exceptions, all 32 bits", "F0 06000040 81 1F 01 00000040 01", new[] { 1073741824f, 5f }],
        ["bitmap exceptions, full block", "05 81 08 0100000000000000 0000000000000080 0A09 00000000 00000000 00000000 00000080", UpTenThenDown],
        ["variable-byte exceptions", "64 42 02 1A01 05 09 01 04", new[] { 100f, 101f, 112f, 111f, 111f, 92f }],
        ["variable-byte exceptions of 2 to 5 bytes", "00 40 04 B203 F20000 F9020001 FA04000001 00 01 02 03", new[] { 0f, 218f, -40831f, -8062f, 8380548f }],
        ["variable-byte exceptions, full block", "05 41 02 00000000 00000000 00000000 00000080 0A 09 00 7F", UpTenThenDown],
        ["raw exceptions", "64 42 02 1A01 FF 05000000 09000000 01 04", new[] { 100f, 101f, 112f, 111f, 111f, 92f }],
        ["raw exceptions, full block", "05 41 02 00000000 00000000 00000000 00000080 FF 0A000000 09000000 00 7F", UpTenThenDown],
    ];

    [TestMethod]
    [DynamicData(nameof(ValidStreams))]
    public async Task ValidStream_GivesItsValues(string name, string stream, float[] values)
    {
        using var file = await OpenAsync(OneChunkFile(Hex(stream), values.Length));
        CollectionAssert.AreEqual(Bits(values), Bits(await file.Root.ReadAsync()), name);
    }

    [TestMethod]
    [DynamicData(nameof(ValidStreams))]
    public async Task StreamCutShortAnywhere_Throws(string name, string stream, float[] values)
    {
        // From 1 byte, because a chunk of none is an empty one
        var bytes = Hex(stream);
        for (var length = 1; length < bytes.Length; length++)
            await AssertCorruptAsync(OneChunkFile(bytes[..length], values.Length), $"{name}, cut to {length} bytes");
    }

    [TestMethod]
    [DynamicData(nameof(ValidStreams))]
    public async Task BytesAfterTheStream_Throw(string name, string stream, float[] values)
    {
        await AssertCorruptAsync(OneChunkFile([.. Hex(stream), 0], values.Length), name);
    }

    /// <summary>Every stream is as long as its headers say, so that only the check in question can reject it.</summary>
    [TestMethod]
    [DataRow("F8 0000000000", 1, DisplayName = "first value of 6 bytes")]
    [DataRow("FF 0000000000000000", 1, DisplayName = "first value of 9 bytes")]
    [DataRow("F1 00000000", 1, DisplayName = "first value over 32 bits")]
    [DataRow("00 21 0102030405", 2, DisplayName = "plain: width over 32")]
    [DataRow("00 E1 0102030405", 2, DisplayName = "constant: width over 32")]
    [DataRow("00 A0 01 01 01 01020304", 2, DisplayName = "bitmap: width leaves no bits for exceptions")]
    [DataRow("00 81 00 01 01", 2, DisplayName = "bitmap: exception width of 0")]
    [DataRow("00 81 20 01 01020304 01", 2, DisplayName = "bitmap: exception width over what is left of 32")]
    [DataRow("64 82 04 32 95 1A01", 6, DisplayName = "bitmap: exception after the block's last value")]
    [DataRow("00 60 01 01020304 01 00", 2, DisplayName = "variable-byte: width leaves no bits for exceptions")]
    [DataRow("00 41 00 0B FF", 6, DisplayName = "variable-byte: no exceptions")]
    [DataRow("00 40 02 01 01 00 00", 2, DisplayName = "variable-byte: more exceptions than values")]
    [DataRow("00 40 01 FB0102030405 00", 2, DisplayName = "variable-byte: exception of over 4 extra bytes")]
    [DataRow("00 40 02 01 FF010203040506070809 00 01", 3, DisplayName = "variable-byte: raw marker after the first exception")]
    [DataRow("00 40 01 01 01", 2, DisplayName = "variable-byte: position after the block's last value")]
    public async Task CorruptStream_Throws(string stream, int valueCount)
    {
        await AssertCorruptAsync(OneChunkFile(Hex(stream), valueCount), stream);
    }

    [TestMethod]
    public async Task OnlyTheLargestInteger_IsMissing()
    {
        // int.MaxValue and the integer below it by turns, which are the same float. 19 values, so that vectors of 4 or 8
        // leave some of each over
        using var file = await OpenAsync(OneChunkFile(Hex("F0 FFFFFF7F 02 9999999909"), 19));
        var expected = Enumerable.Range(0, 19).Select(i => i % 2 == 0 ? float.NaN : 2147483648f).ToArray();
        CollectionAssert.AreEqual(Bits(expected), Bits(await file.Root.ReadAsync()));
        CollectionAssert.AreEqual(Bits(expected[1..4]), Bits(await file.Root.ReadAsync([0, 1], [1, 3])));
    }

    [TestMethod]
    public async Task ScaleAndOffset_AreAppliedInOrder()
    {
        // The integers are 9, 3, -5 and 1234567. Multiplying 9 by 0.1f would give another float than dividing it by 10
        var stream = Hex("09 20 0B000000 0F000000 18AD2500");
        using var scaled = await OpenAsync(V3File(PforDelta2D, scaleFactor: 10, addOffset: 0, [1, 4], [1, 4], stream));
        CollectionAssert.AreEqual(Bits([0.9f, 0.3f, -0.5f, 123456.7f]), Bits(await scaled.Root.ReadAsync()));

        // 0.3f is a little over 0.3, which shows in the difference to 0.25
        using var offset = await OpenAsync(V3File(PforDelta2D, scaleFactor: 10, addOffset: 0.25f, [1, 4], [1, 4], stream));
        CollectionAssert.AreEqual(Bits([0.65f, 0.050000011920929f, -0.75f, 123456.45f]), Bits(await offset.Root.ReadAsync()));
    }

    [TestMethod]
    public async Task RowFilter_WrapsAt32Bits()
    {
        // The rows are stored as [2^31 - 128, 5] and [256, -10], and the second is added to the first
        using var file = await OpenAsync(V3File(PforDelta2D, scaleFactor: 1, addOffset: 0, [2, 2], [2, 2],
            Hex("F0 80FFFF7F 20 F5FEFFFF F6010000 13020000")));
        CollectionAssert.AreEqual(new[] { 2147483520f, 5f, -2147483520f, -5f }, await file.Root.ReadAsync());
    }

    [TestMethod]
    public async Task RowFilter_WrapsAt32Bits_AlongLongRows()
    {
        // Two rows of 19 values, so that vectors of 4 or 8 leave some of each over. All the integers stored are 2^30, so
        // the second row is 2^31, which wraps
        using var file = await OpenAsync(V3File(PforDelta2D, scaleFactor: 1, addOffset: 0, [2, 19], [2, 19], Hex("F0 00000040 C0")));
        CollectionAssert.AreEqual(
            (float[])[.. Enumerable.Repeat(1073741824f, 19), .. Enumerable.Repeat(-2147483648f, 19)], await file.Root.ReadAsync());
    }

    [TestMethod]
    public async Task EmptyChunkInV3File_IsNaN()
    {
        // The middle one of three chunks of [1, 2] has no bytes
        using var file = await OpenAsync(V3File(PforDelta2D, scaleFactor: 1, addOffset: 0, [1, 6], [1, 2], Hex("05 C0"), [], Hex("05 C2 02")));
        CollectionAssert.AreEqual(new[] { 5f, 5f, float.NaN, float.NaN, 5f, 6f }, await file.Root.ReadAsync());
        Assert.IsTrue(float.IsNaN((await file.Root.ReadAsync([0, 3], [1, 1])).Single()));
    }

    [TestMethod]
    public async Task LegacyV2File_GivesItsValues()
    {
        // [2, 3] in chunks of [2, 2], so the second chunk's rows are one value long. The integers are [7, 3], [8, -2] in
        // the first chunk and [40000], [40001] in the second
        using var file = await OpenAsync(V2File(PforDelta2D, scaleFactor: 10, [2, 3], [2, 2], Hex("07 04 370B"), Hex("C0 409C 11 7D3801")));
        Assert.AreEqual(2, file.Root.CompressionType);
        CollectionAssert.AreEqual(new[] { 0.7f, 0.3f, 4000f, 0.8f, -0.2f, 4000.1f }, await file.Root.ReadAsync());
        CollectionAssert.AreEqual(new[] { -0.2f, 4000.1f }, await file.Root.ReadAsync([1, 1], [1, 2]));
    }

    /// <summary>129 values whose first difference is 10 and last is -10, both exceptions in a full block.</summary>
    private static float[] UpTenThenDown => [5f, .. Enumerable.Repeat(15f, 127), 5f];

    private static byte[] OneChunkFile(byte[] stream, int valueCount) =>
        V3File(PforDelta2D, scaleFactor: 1, addOffset: 0, [1, (ulong)valueCount], [1, (ulong)valueCount], stream);
}
