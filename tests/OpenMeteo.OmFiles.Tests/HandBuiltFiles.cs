using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace OpenMeteo.OmFiles.Tests;

/// <summary>Builds OM files in memory around chunk streams written by hand, and checks how they read.</summary>
internal static class HandBuiltFiles
{
    /// <summary>Bytes from hexadecimal, which may be spaced out to show its parts.</summary>
    public static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", ""));

    public static uint[] Bits(float[] values) => values.Select(BitConverter.SingleToUInt32Bits).ToArray();

    public static Task<OmFileReader> OpenAsync(byte[] file) => OmFileReader.OpenAsync(new OmMemoryBackend(file));

    /// <summary>Checks that the file opens, but reading its root throws, with a message that suits every format.</summary>
    public static async Task AssertCorruptAsync(byte[] file, string message)
    {
        using var reader = await OpenAsync(file);
        var error = await Assert.ThrowsExactlyAsync<OmFileException>(() => reader.Root.ReadAsync(), message);
        Assert.DoesNotContain("FPX_XOR2D", error.Message, message);
    }

    /// <summary>A v3 file whose root is a float array. Holds fewer than 64 chunks, each of less than 256 bytes.</summary>
    public static byte[] V3File(byte compressionType, float scaleFactor, float addOffset, ulong[] dimensions, ulong[] chunks, params byte[][] streams)
    {
        const string name = "data";
        List<byte> file = [(byte)'O', (byte)'M', 3];

        // The chunk index: where the first chunk starts, then a block of 8-bit differences, which are the chunks' lengths
        byte[] index = [(byte)file.Count, 0x08, .. streams.Select(stream => checked((byte)stream.Length))];
        foreach (var stream in streams) file.AddRange(stream);
        var indexOffset = file.Count;
        file.AddRange(index);

        var headerOffset = file.Count;
        file.AddRange([(byte)OmDataType.FloatArray, compressionType, (byte)name.Length, 0, 0, 0, 0, 0]);
        AddUInt64s(file, (ulong)index.Length, (ulong)indexOffset, (ulong)dimensions.Length);
        AddSingles(file, scaleFactor, addOffset);
        AddUInt64s(file, [.. dimensions, .. chunks]);
        file.AddRange(Encoding.UTF8.GetBytes(name));
        var headerLength = file.Count - headerOffset;

        file.AddRange([(byte)'O', (byte)'M', 3, 0, 0, 0, 0, 0]);
        AddUInt64s(file, (ulong)headerOffset, (ulong)headerLength);
        return [.. file];
    }

    /// <summary>A legacy v2 file, which always holds one float array and has no add offset.</summary>
    public static byte[] V2File(byte compressionType, float scaleFactor, ulong[] dimensions, ulong[] chunks, params byte[][] streams)
    {
        List<byte> file = [(byte)'O', (byte)'M', 2, compressionType];
        AddSingles(file, scaleFactor);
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
