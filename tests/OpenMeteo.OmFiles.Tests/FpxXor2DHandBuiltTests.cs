using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace OpenMeteo.OmFiles.Tests;

/// <summary>
/// FPX_XOR2D streams written by hand, in files built in memory: blocks an encoder rarely or never writes, corrupt data,
/// empty chunks and legacy v2 files. Streams are in hexadecimal, and values are given as their bits.
/// <para>
/// A stream is blocks of up to 128 values, each a shift byte, a header byte and the packed differences. The header's top two
/// bits say how they are packed and the other six are their width. A difference is bit-reversed and shifted right, so
/// with a shift of 0 its lowest bit is the float's sign.
/// </para>
/// </summary>
[TestClass]
public class FpxXor2DHandBuiltTests
{
    private const uint Two = 0x40000000, MinusTwo = 0xC0000000, MinusZero = 0x80000000;

    private static IEnumerable<object[]> ValidStreams =>
    [
        ["plain", "00 02 93 01", new[] { MinusTwo, MinusTwo, Two, 0u, MinusZero }],
        ["plain, all 32 bits", "00 20 78563412", new[] { 0x1E6A2C48u }],
        // A full block is interleaved in 4 lanes: the first bits of bytes 0 and 4 are values 0 and 1
        ["plain, full block", "01 01 01000000 01000000 00000000 00000000", FullBlock(Two, 0)],
        ["constant", "01 C1 01", new[] { Two, 0u, Two, 0u, Two }],
        ["constant, all 32 bits", "00 E0 78563412", new[] { 0x1E6A2C48u, 0u, 0x1E6A2C48u }],
        ["bitmap exceptions", "02 81 06 09 FF07 0B", new[] { 0x3F800000u, 0x1F800000u, 0x1F800000u, 0x20800000u, 0x20800000u }],
        ["bitmap exceptions, all 32 bits", "00 81 1F 01 3C2B1A09 01", new[] { 0x9E6A2C48u }],
        ["variable-byte exceptions", "02 41 02 0B 3F 1F 00 03", new[] { 0x3F800000u, 0x1F800000u, 0x1F800000u, 0x20800000u, 0x20800000u }],
        ["variable-byte exceptions of 2 to 5 bytes", "00 40 04 B202 F20300 F9010203 FA78563412 00 01 02 03", new[] { 0xCD800000u, 0xE0828000u, 0x60C24000u, 0x7EA86C48u }],
        ["raw exceptions", "02 41 02 0B FF 3F000000 1F000000 00 03", new[] { 0x3F800000u, 0x1F800000u, 0x1F800000u, 0x20800000u, 0x20800000u }],
        // The second block's differences aren't zero, but a shift of 32 drops all of their bits
        ["shift of 32", "01 40 01 01 00  20 02 0F", FullBlock(Two, Two).Concat([Two, Two]).ToArray()],
    ];

    [TestMethod]
    [DynamicData(nameof(ValidStreams))]
    public async Task ValidStream_GivesItsValues(string name, string stream, uint[] bits)
    {
        CollectionAssert.AreEqual(bits, await ReadBitsAsync(stream, bits.Length), name);
    }

    [TestMethod]
    [DynamicData(nameof(ValidStreams))]
    public async Task StreamCutShortAnywhere_Throws(string name, string stream, uint[] bits)
    {
        // From 1 byte, because a chunk of none is an empty one
        var bytes = Hex(stream);
        for (var length = 1; length < bytes.Length; length++)
            await AssertCorruptAsync(bytes[..length], bits.Length, $"{name}, cut to {length} bytes");
    }

    [TestMethod]
    [DynamicData(nameof(ValidStreams))]
    public async Task BytesAfterTheStream_Throw(string name, string stream, uint[] bits)
    {
        await AssertCorruptAsync([.. Hex(stream), 0], bits.Length, name);
    }

    /// <summary>Every stream is as long as its headers say, so that only the check in question can reject it.</summary>
    [TestMethod]
    [DataRow("21 00", 5, DisplayName = "shift over 32")]
    [DataRow("00 21 0102030405", 1, DisplayName = "plain: width over 32")]
    [DataRow("00 E1 0102030405", 1, DisplayName = "constant: width over 32")]
    [DataRow("00 A0 01 01 01 01020304", 1, DisplayName = "bitmap: width leaves no bits for exceptions")]
    [DataRow("00 81 00 01 01", 1, DisplayName = "bitmap: exception width of 0")]
    [DataRow("00 81 20 01 01020304 01", 1, DisplayName = "bitmap: exception width over what is left of 32")]
    [DataRow("02 81 06 29 FF07 0B", 5, DisplayName = "bitmap: exception after the block's last value")]
    [DataRow("00 60 01 01020304 01 00", 1, DisplayName = "variable-byte: width leaves no bits for exceptions")]
    [DataRow("02 41 00 0B FF", 5, DisplayName = "variable-byte: no exceptions")]
    [DataRow("00 40 02 01 01 00 00", 1, DisplayName = "variable-byte: more exceptions than values")]
    [DataRow("00 40 01 FB0102030405 00", 1, DisplayName = "variable-byte: exception of over 4 extra bytes")]
    [DataRow("00 40 02 01 FF010203040506070809 00 01", 2, DisplayName = "variable-byte: raw marker after the first exception")]
    [DataRow("00 40 01 01 01", 1, DisplayName = "variable-byte: position after the block's last value")]
    [DataRow("20 21 0102030405", 1, DisplayName = "shift of 32: width over 32")]
    [DataRow("20 81 00 01 01", 1, DisplayName = "shift of 32: exception width of 0")]
    [DataRow("20 40 01 01 01", 1, DisplayName = "shift of 32: position after the block's last value")]
    public async Task CorruptStream_Throws(string stream, int valueCount)
    {
        await AssertCorruptAsync(Hex(stream), valueCount, stream);
    }

    [TestMethod]
    public async Task EmptyChunkInV3File_IsNaN()
    {
        // The middle one of three chunks of [1, 2] has no bytes
        using var file = await OpenAsync(V3File([1, 6], [1, 2], Hex("00 C0"), [], Hex("01 C1 01")));
        var values = await file.Root.ReadAsync();
        CollectionAssert.AreEqual(new[] { 0f, 0f, float.NaN, float.NaN, 2f, 0f }, values);
        Assert.IsTrue(float.IsNaN((await file.Root.ReadAsync([0, 3], [1, 1])).Single()));
    }

    [TestMethod]
    public async Task LegacyV2File_GivesItsValues()
    {
        // [2, 3] in chunks of [2, 2], so the second chunk's rows are one value long. The second row is stored XORed with the first
        using var file = await OpenAsync(V2File([2, 3], [2, 2], Hex("00 02 93"), Hex("01 C1 01")));
        Assert.AreEqual(1, file.Root.CompressionType);
        CollectionAssert.AreEqual(new[] { MinusTwo, MinusTwo, Two, MinusZero, MinusTwo, Two }, Bits(await file.Root.ReadAsync()));
        CollectionAssert.AreEqual(new[] { MinusTwo, Two }, Bits(await file.Root.ReadAsync([1, 1], [1, 2])));
    }

    private static uint[] FullBlock(uint first, uint others) => [first, .. Enumerable.Repeat(others, 127)];

    private static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", ""));

    private static uint[] Bits(float[] values) => values.Select(BitConverter.SingleToUInt32Bits).ToArray();

    private static async Task<uint[]> ReadBitsAsync(string stream, int valueCount)
    {
        using var file = await OpenAsync(OneChunkFile(Hex(stream), valueCount));
        return Bits(await file.Root.ReadAsync());
    }

    private static async Task AssertCorruptAsync(byte[] stream, int valueCount, string message)
    {
        using var file = await OpenAsync(OneChunkFile(stream, valueCount));
        await Assert.ThrowsExactlyAsync<OmFileException>(() => file.Root.ReadAsync(), message);
    }

    private static Task<OmFileReader> OpenAsync(byte[] file) => OmFileReader.OpenAsync(new OmMemoryBackend(file));

    private static byte[] OneChunkFile(byte[] stream, int valueCount) => V3File([1, (ulong)valueCount], [1, (ulong)valueCount], stream);

    /// <summary>A v3 file whose root is an FPX_XOR2D float array. Holds fewer than 64 chunks, each of less than 256 bytes.</summary>
    private static byte[] V3File(ulong[] dimensions, ulong[] chunks, params byte[][] streams)
    {
        const string name = "data";
        List<byte> file = [(byte)'O', (byte)'M', 3];

        // The chunk index: where the first chunk starts, then a block of 8-bit differences, which are the chunks' lengths
        byte[] index = [(byte)file.Count, 0x08, .. streams.Select(stream => checked((byte)stream.Length))];
        foreach (var stream in streams) file.AddRange(stream);
        var indexOffset = file.Count;
        file.AddRange(index);

        var headerOffset = file.Count;
        file.AddRange([(byte)OmDataType.FloatArray, 1, (byte)name.Length, 0, 0, 0, 0, 0]);
        AddUInt64s(file, (ulong)index.Length, (ulong)indexOffset, (ulong)dimensions.Length);
        AddSingles(file, 1, 0); // scale factor and offset
        AddUInt64s(file, [.. dimensions, .. chunks]);
        file.AddRange(Encoding.UTF8.GetBytes(name));
        var headerLength = file.Count - headerOffset;

        file.AddRange([(byte)'O', (byte)'M', 3, 0, 0, 0, 0, 0]);
        AddUInt64s(file, (ulong)headerOffset, (ulong)headerLength);
        return [.. file];
    }

    /// <summary>A legacy v2 file marked compression 1. Its scale factor isn't 1, and shouldn't be applied.</summary>
    private static byte[] V2File(ulong[] dimensions, ulong[] chunks, params byte[][] streams)
    {
        List<byte> file = [(byte)'O', (byte)'M', 2, 1];
        AddSingles(file, 20);
        AddUInt64s(file, [.. dimensions, .. chunks]);
        // The chunk index: where each chunk ends, counted from the first one's start
        ulong end = 0;
        foreach (var stream in streams) AddUInt64s(file, end += (ulong)stream.Length);
        foreach (var stream in streams) file.AddRange(stream);
        return [.. file];
    }

    private static void AddUInt64s(List<byte> file, params ulong[] values)
    {
        var bytes = new byte[8];
        foreach (var value in values)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
            file.AddRange(bytes);
        }
    }

    private static void AddSingles(List<byte> file, params float[] values)
    {
        var bytes = new byte[4];
        foreach (var value in values)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes, value);
            file.AddRange(bytes);
        }
    }
}
