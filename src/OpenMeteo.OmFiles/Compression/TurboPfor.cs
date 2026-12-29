using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace OpenMeteo.OmFiles.Compression;

/// <summary>
/// Pure C# decoder for the TurboPFor streams om-file-format writes (see om_compression.c / vp4d.c upstream).
/// These variants are implemented:
/// <list type="bullet">
/// <item>16-bit zigzag-delta (<c>pfor_decode_z16</c>): chunk payloads of PFOR_DELTA2D_INT16 arrays.</item>
/// <item>32-bit zigzag-delta (<c>pfor_decode_z32</c>): chunk payloads of PFOR_DELTA2D float arrays.</item>
/// <item>32-bit XOR floats (<c>fpx_decode_32</c>): chunk payloads of FPX_XOR2D arrays.</item>
/// <item>64-bit delta (<c>pfor_decode_d64</c>): the compressed chunk index (LUT) of v3 files.</item>
/// </list>
/// Stream layout: a variable-length seed value (except in XOR streams, which start from 0), then blocks of up to 128
/// values. Full 128-value blocks of 16 or 32 bits use TurboPFor's "vertical" SIMD bit layout (8 interleaved 16-bit
/// lanes, or 4 of 32 bits); shorter blocks and all 64-bit blocks use a plain little-endian bitstream.
/// </summary>
internal static class TurboPfor
{
    private const int BlockSize = 128;

    // ===================================================================== 16-bit zigzag-delta

    /// <summary>Decode <paramref name="output"/>.Length values. Returns bytes consumed.</summary>
    public static int DecodeZigzag16(ReadOnlySpan<byte> input, Span<short> output)
    {
        var count = output.Length;
        if (count == 0) return 0;
        var pos = ReadSeed(input, 16, out var seed);
        var start = (ushort)seed;
        var outU = MemoryMarshal.Cast<short, ushort>(output);
        outU[0] = start;

        Span<ushort> exceptions = stackalloc ushort[BlockSize + 8];
        var done = 1;
        while (done < count)
        {
            var n = Math.Min(BlockSize, count - done);
            var block = outU.Slice(done, n);
            pos += DecodeBlock16(input[pos..], block, exceptions);
            start = ZigzagDeltaInPlace(block, start);
            done += n;
        }
        return pos;
    }

    private static int DecodeBlock16(ReadOnlySpan<byte> input, Span<ushort> output, Span<ushort> exceptions)
    {
        var n = output.Length;
        var vertical = n == BlockSize;
        int header = input[0];
        var b = header & 0x3f;

        switch (header & 0xc0)
        {
            case 0xc0: // every value identical, stored once in (b+7)/8 bytes
            {
                var bytes = (b + 7) / 8;
                uint u = bytes == 0 ? 0u : bytes == 1 ? input[1] : BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(1, 2));
                if (b < 16) u &= (1u << b) - 1;
                output.Fill((ushort)u);
                return 1 + bytes;
            }
            case 0x00: // plain bit packing
                return 1 + Unpack16(input[1..], output, b, vertical);

            case 0x80: // bit-packed exceptions, positions given by a bitmap
            {
                int bx = input[1];
                var p = 2;
                var bitmap = input.Slice(p, (n + 7) / 8);
                p += bitmap.Length;
                var exceptionCount = PopCount(bitmap, n);
                p += UnpackHorizontal16(input[p..], exceptions[..exceptionCount], bx);
                p += Unpack16(input[p..], output, b, vertical);
                var k = 0;
                for (var i = 0; i < bitmap.Length; i++)
                {
                    uint bits = bitmap[i];
                    while (bits != 0)
                    {
                        var j = i * 8 + BitOperations.TrailingZeroCount(bits);
                        output[j] |= (ushort)(exceptions[k++] << b);
                        bits &= bits - 1;
                    }
                }
                return p;
            }
            default: // 0x40: variable-byte exceptions followed by their positions
            {
                int exceptionCount = input[1];
                var p = 2;
                p += Unpack16(input[p..], output, b, vertical);
                p += VarByteDecode16(input[p..], exceptions[..exceptionCount]);
                for (var i = 0; i < exceptionCount; i++)
                    output[input[p + i]] |= (ushort)(exceptions[i] << b);
                return p + exceptionCount;
            }
        }
    }

    private static int Unpack16(ReadOnlySpan<byte> input, Span<ushort> output, int b, bool vertical) =>
        vertical ? UnpackVertical128x16(input, output, b) : UnpackHorizontal16(input, output, b);

    /// <summary>
    /// TurboPFor bitunpack128v16: 128 values in b 16-byte words. Lane j (0..7) of the words is its own
    /// little-endian bitstream holding values j, j+8, j+16, ... so row r of 8 outputs comes from bits [r*b, r*b+b).
    /// </summary>
    private static int UnpackVertical128x16(ReadOnlySpan<byte> input, Span<ushort> output, int b)
    {
        var bytes = 16 * b;
        if (b == 0) { output.Clear(); return 0; }
        var words = MemoryMarshal.Cast<byte, ushort>(input[..bytes]);
        ref var w = ref MemoryMarshal.GetReference(words);
        ref var o = ref MemoryMarshal.GetReference(output);
        var mask = Vector128.Create((ushort)(b == 16 ? 0xffff : (1 << b) - 1));
        for (var row = 0; row < 16; row++)
        {
            var bit = row * b;
            var word = bit >> 4;
            var shift = bit & 15;
            var v = Vector128.ShiftRightLogical(Vector128.LoadUnsafe(ref w, (nuint)(word * 8)), shift);
            if (shift + b > 16)
                v |= Vector128.ShiftLeft(Vector128.LoadUnsafe(ref w, (nuint)((word + 1) * 8)), 16 - shift);
            (v & mask).StoreUnsafe(ref o, (nuint)(row * 8));
        }
        return bytes;
    }

    /// <summary>Plain bitstream, LSB first. Returns ceil(n*b/8) bytes consumed.</summary>
    private static int UnpackHorizontal16(ReadOnlySpan<byte> input, Span<ushort> output, int b)
    {
        var n = output.Length;
        var bytes = (n * b + 7) / 8;
        if (b == 0) { output.Clear(); return 0; }
        // Copy into a zero-padded scratch buffer so every 8-byte load is in bounds without checks
        // (the C code relies on the same trick, see PADDING in om_compression.c).
        Span<byte> padded = stackalloc byte[16 * 16 + 8];
        input[..bytes].CopyTo(padded);
        padded[bytes..(bytes + 8)].Clear();
        ref var src = ref MemoryMarshal.GetReference(padded);
        ref var dst = ref MemoryMarshal.GetReference(output);
        var mask = b == 16 ? 0xffffUL : (1UL << b) - 1;
        var bit = 0;
        for (var i = 0; i < n; i++, bit += b)
        {
            var word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, bit >> 3));
            Unsafe.Add(ref dst, i) = (ushort)((word >> (bit & 7)) & mask);
        }
        return bytes;
    }

    /// <summary>TurboVByte (vbdec16). Byte 255 marks a raw little-endian array.</summary>
    private static int VarByteDecode16(ReadOnlySpan<byte> input, Span<ushort> output)
    {
        if (input[0] == 255)
        {
            MemoryMarshal.Cast<byte, ushort>(input.Slice(1, output.Length * 2)).CopyTo(output);
            return 1 + output.Length * 2;
        }
        var p = 0;
        for (var i = 0; i < output.Length; i++)
        {
            p += ReadVarByte(input[p..], out var v);
            output[i] = (ushort)v;
        }
        return p;
    }

    /// <summary>
    /// values[i] = start += zigzag(values[i]). Eight lanes at a time: zigzag-decode, then an in-register
    /// prefix sum (shift by 1, 2, 4 lanes and add) plus the running total carried from the previous vector.
    /// </summary>
    private static ushort ZigzagDeltaInPlace(Span<ushort> values, ushort start)
    {
        var i = 0;
        if (Sse2.IsSupported || AdvSimd.IsSupported)
        {
            ref var p = ref MemoryMarshal.GetReference(values);
            var carry = Vector128.Create(start);
            var one = Vector128<ushort>.One;
            for (; i + 8 <= values.Length; i += 8)
            {
                var z = Vector128.LoadUnsafe(ref p, (nuint)i);
                var x = Vector128.ShiftRightLogical(z, 1) ^ (Vector128<ushort>.Zero - (z & one));
                x += ShiftLanesUp(x, 1);
                x += ShiftLanesUp(x, 2);
                x += ShiftLanesUp(x, 4);
                x += carry;
                x.StoreUnsafe(ref p, (nuint)i);
                carry = Vector128.Create(x.GetElement(7));
            }
            start = carry.GetElement(0);
        }
        for (; i < values.Length; i++)
        {
            int z = values[i];
            start = (ushort)(start + ((z >> 1) ^ -(z & 1)));
            values[i] = start;
        }
        return start;
    }

    /// <summary>Move each 16-bit lane up by <paramref name="lanes"/>, filling with zeros (pslldq / ext).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> ShiftLanesUp(Vector128<ushort> v, [ConstantExpected(Min = 1, Max = 4)] byte lanes)
    {
        if (Sse2.IsSupported)
            return lanes switch
            {
                1 => Sse2.ShiftLeftLogical128BitLane(v, 2),
                2 => Sse2.ShiftLeftLogical128BitLane(v, 4),
                _ => Sse2.ShiftLeftLogical128BitLane(v, 8),
            };
        return lanes switch
        {
            1 => AdvSimd.ExtractVector128(Vector128<ushort>.Zero, v, 7),
            2 => AdvSimd.ExtractVector128(Vector128<ushort>.Zero, v, 6),
            _ => AdvSimd.ExtractVector128(Vector128<ushort>.Zero, v, 4),
        };
    }

    // ===================================================================== 32-bit zigzag-delta

    /// <summary>
    /// pfor_decode_z32: decode <paramref name="output"/>.Length values. Returns bytes consumed. Each value is the one
    /// before plus a zigzag-encoded difference, wrapping at 32 bits. Makes the same checks as the C code.
    /// </summary>
    /// <exception cref="OmFileException">The stream is corrupt or ends early.</exception>
    public static int DecodeZigzag32(ReadOnlySpan<byte> input, Span<int> output)
    {
        if (output.Length == 0) return 0;
        var values = MemoryMarshal.Cast<int, uint>(output);
        var rest = input;
        var previous = values[0] = TakeSeed32(ref rest);

        Span<uint> exceptions = stackalloc uint[BlockSize];
        for (var done = 1; done < values.Length; done += BlockSize)
        {
            var block = values.Slice(done, Math.Min(BlockSize, values.Length - done));
            DecodeBlock32(ref rest, block, exceptions);
            previous = ZigzagDeltaInPlace(block, previous);
        }
        return input.Length - rest.Length;
    }

    /// <summary>The 16-bit <see cref="ZigzagDeltaInPlace(Span{ushort}, ushort)"/> with 4 lanes of 32 bits, so the prefix sum takes 2 steps.</summary>
    private static uint ZigzagDeltaInPlace(Span<uint> values, uint start)
    {
        var i = 0;
        if (Sse2.IsSupported || AdvSimd.IsSupported)
        {
            ref var p = ref MemoryMarshal.GetReference(values);
            var carry = Vector128.Create(start);
            var one = Vector128<uint>.One;
            for (; i + 4 <= values.Length; i += 4)
            {
                var z = Vector128.LoadUnsafe(ref p, (nuint)i);
                var x = Vector128.ShiftRightLogical(z, 1) ^ (Vector128<uint>.Zero - (z & one));
                // ShiftLanesUp counts 16-bit lanes
                x += ShiftLanesUp(x.AsUInt16(), 2).AsUInt32();
                x += ShiftLanesUp(x.AsUInt16(), 4).AsUInt32();
                x += carry;
                x.StoreUnsafe(ref p, (nuint)i);
                carry = Vector128.Shuffle(x, Vector128.Create(3u, 3, 3, 3));
            }
            start = carry.GetElement(0);
        }
        for (; i < values.Length; i++)
            values[i] = start += (values[i] >> 1) ^ (0 - (values[i] & 1));
        return start;
    }

    /// <summary>The stream's first value, once it has passed the checks of seed() in om_compression.c.</summary>
    private static uint TakeSeed32(ref ReadOnlySpan<byte> input)
    {
        Check(input.Length > 0);
        // The first byte's leading ones say how many bytes follow it. 5 bytes hold up to 35 bits.
        var length = 1 + BitOperations.LeadingZeroCount((uint)(byte)~input[0]) - 24;
        Check(length <= 5);
        ReadSeed(Take(ref input, length), 32, out var value);
        Check(value <= uint.MaxValue);
        return (uint)value;
    }

    // ===================================================================== 32-bit XOR floats (FPX)

    /// <summary>
    /// fpx_decode_32: decode the bits of <paramref name="output"/>.Length floats. Returns bytes consumed. Each value is
    /// XORed with the one before. A block starts with how many leading zeros all its differences share; the
    /// differences are stored without those, bit-reversed, in one packed block. Makes the same checks as the C code.
    /// </summary>
    /// <exception cref="OmFileException">The stream is corrupt or ends early.</exception>
    public static int DecodeXor32(ReadOnlySpan<byte> input, Span<uint> output)
    {
        Span<uint> exceptions = stackalloc uint[BlockSize];
        var rest = input;
        var previous = 0u;
        for (var done = 0; done < output.Length; done += BlockSize)
        {
            var block = output.Slice(done, Math.Min(BlockSize, output.Length - done));
            int shift = TakeByte(ref rest);
            Check(shift <= 32);
            DecodeBlock32(ref rest, block, exceptions);
            if (shift == 32)
            {
                // Every difference is zero. C# would take the shift count modulo 32 and not shift at all.
                block.Fill(previous);
                continue;
            }
            for (var i = 0; i < block.Length; i++)
                block[i] = previous ^= ReverseBits(block[i]) >> shift;
        }
        return input.Length - rest.Length;
    }

    /// <summary>Unpacks the block that <paramref name="input"/> starts with, and moves it past that.</summary>
    private static void DecodeBlock32(ref ReadOnlySpan<byte> input, scoped Span<uint> output, scoped Span<uint> exceptions)
    {
        var n = output.Length;
        int header = TakeByte(ref input);
        var b = header & 0x3f;

        switch (header & 0xc0)
        {
            case 0xc0: // every value identical, stored once in (b+7)/8 bytes
                Check(b <= 32);
                UnpackHorizontal32(ref input, output[..1], b);
                output.Fill(output[0]);
                break;

            case 0x00: // plain bit packing
                Check(b <= 32);
                Unpack32(ref input, output, b);
                break;

            case 0x80: // bit-packed exceptions, positions given by a bitmap
            {
                int bx = TakeByte(ref input);
                Check(b < 32 && bx >= 1 && bx <= 32 - b);
                var bitmap = Take(ref input, (n + 7) / 8);
                Check((n & 7) == 0 || bitmap[^1] >> (n & 7) == 0);
                UnpackHorizontal32(ref input, exceptions[..PopCount(bitmap, n)], bx);
                Unpack32(ref input, output, b);
                var k = 0;
                for (var i = 0; i < n; i++)
                    if ((bitmap[i >> 3] >> (i & 7) & 1) != 0)
                        output[i] |= exceptions[k++] << b;
                break;
            }
            default: // 0x40: variable-byte exceptions followed by their positions
            {
                int exceptionCount = TakeByte(ref input);
                Check(b < 32 && exceptionCount >= 1 && exceptionCount <= n);
                Unpack32(ref input, output, b);
                VarByteDecode32(ref input, exceptions[..exceptionCount]);
                var positions = Take(ref input, exceptionCount);
                for (var i = 0; i < positions.Length; i++)
                {
                    Check(positions[i] < n);
                    output[positions[i]] |= exceptions[i] << b;
                }
                break;
            }
        }
    }

    private static void Unpack32(ref ReadOnlySpan<byte> input, scoped Span<uint> output, int b)
    {
        if (output.Length == BlockSize) UnpackVertical128x32(ref input, output, b);
        else UnpackHorizontal32(ref input, output, b);
    }

    /// <summary>
    /// TurboPFor bitunpack128v32: like <see cref="UnpackVertical128x16"/>, but with 4 lanes of 32 bits, so lane j (0..3)
    /// holds values j, j+4, j+8, ...
    /// </summary>
    private static void UnpackVertical128x32(ref ReadOnlySpan<byte> input, scoped Span<uint> output, int b)
    {
        if (b == 0) { output.Clear(); return; }
        var words = MemoryMarshal.Cast<byte, uint>(Take(ref input, 16 * b));
        ref var w = ref MemoryMarshal.GetReference(words);
        ref var o = ref MemoryMarshal.GetReference(output);
        var mask = Vector128.Create(b == 32 ? uint.MaxValue : (1u << b) - 1);
        for (var row = 0; row < BlockSize / 4; row++)
        {
            var bit = row * b;
            var word = bit >> 5;
            var shift = bit & 31;
            var v = Vector128.ShiftRightLogical(Vector128.LoadUnsafe(ref w, (nuint)(word * 4)), shift);
            if (shift + b > 32)
                v |= Vector128.ShiftLeft(Vector128.LoadUnsafe(ref w, (nuint)((word + 1) * 4)), 32 - shift);
            (v & mask).StoreUnsafe(ref o, (nuint)(row * 4));
        }
    }

    /// <summary>Plain bitstream of ceil(n*b/8) bytes, LSB first.</summary>
    private static void UnpackHorizontal32(ref ReadOnlySpan<byte> input, scoped Span<uint> output, int b)
    {
        var packed = Take(ref input, (output.Length * b + 7) / 8);
        var mask = (1UL << b) - 1;
        for (var i = 0; i < output.Length; i++)
        {
            var bit = i * b;
            output[i] = (uint)(ReadUInt64Padded(packed, bit >> 3, packed.Length) >> (bit & 7) & mask);
        }
    }

    /// <summary>TurboVByte (vbdec32). A first byte of 255 marks a raw little-endian array.</summary>
    private static void VarByteDecode32(ref ReadOnlySpan<byte> input, scoped Span<uint> output)
    {
        Check(input.Length > 0);
        if (input[0] == 255)
        {
            MemoryMarshal.Cast<byte, uint>(Take(ref input, 1 + output.Length * 4)[1..]).CopyTo(output);
            return;
        }
        for (var i = 0; i < output.Length; i++)
        {
            Check(input.Length > 0);
            var extra = input[0] switch { < 177 => 0, < 241 => 1, < 249 => 2, var first => first - 249 + 3 };
            Check(extra <= 4);
            ReadVarByte(Take(ref input, 1 + extra), out var v);
            output[i] = (uint)v;
        }
    }

    private static byte TakeByte(ref ReadOnlySpan<byte> input) => Take(ref input, 1)[0];

    /// <summary>The next <paramref name="length"/> bytes of <paramref name="input"/>, which is moved past them.</summary>
    private static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> input, int length)
    {
        Check(length <= input.Length);
        var taken = input[..length];
        input = input[length..];
        return taken;
    }

    private static void Check(bool valid)
    {
        if (!valid) ThrowCorrupt();
    }

    [DoesNotReturn]
    private static void ThrowCorrupt() => throw new OmFileException("Corrupt compressed data.");

    private static uint ReverseBits(uint v)
    {
        if (ArmBase.IsSupported) return ArmBase.ReverseElementBits(v);
        v = (v >> 1 & 0x55555555) | (v & 0x55555555) << 1;
        v = (v >> 2 & 0x33333333) | (v & 0x33333333) << 2;
        v = (v >> 4 & 0x0f0f0f0f) | (v & 0x0f0f0f0f) << 4;
        return BinaryPrimitives.ReverseEndianness(v);
    }

    // ===================================================================== 64-bit delta (LUT)

    /// <summary>pfor_decode_d64: decode output.Length values. Returns bytes consumed.</summary>
    public static int DecodeDelta64(ReadOnlySpan<byte> input, Span<ulong> output)
    {
        var count = output.Length;
        if (count == 0) return 0;
        var pos = ReadSeed(input, 64, out var start);
        output[0] = start;
        Span<ulong> exceptions = stackalloc ulong[BlockSize + 8];
        var done = 1;
        while (done < count)
        {
            var n = Math.Min(BlockSize, count - done);
            var block = output.Slice(done, n);
            pos += DecodeBlock64(input[pos..], block, exceptions);
            for (var i = 0; i < block.Length; i++)
                block[i] = start += block[i];
            done += n;
        }
        return pos;
    }

    private static int DecodeBlock64(ReadOnlySpan<byte> input, Span<ulong> output, Span<ulong> exceptions)
    {
        var n = output.Length;
        int header = input[0];
        var b = header & 0x3f;
        switch (header & 0xc0)
        {
            case 0xc0:
            {
                if (b == 63) b = 64;
                var bytes = (b + 7) / 8;
                Span<byte> tmp = stackalloc byte[8];
                tmp.Clear();
                input.Slice(1, bytes).CopyTo(tmp);
                var u = BinaryPrimitives.ReadUInt64LittleEndian(tmp);
                if (b < 64) u &= (1UL << b) - 1;
                output.Fill(u);
                return 1 + bytes;
            }
            case 0x00:
                if (b == 63) b = 64;
                return 1 + UnpackHorizontal64(input[1..], output, b);
            case 0x80:
            {
                int bx = input[1];
                var p = 2;
                var bitmap = input.Slice(p, (n + 7) / 8);
                p += bitmap.Length;
                var exceptionCount = PopCount(bitmap, n);
                p += UnpackHorizontal64(input[p..], exceptions[..exceptionCount], bx);
                p += UnpackHorizontal64(input[p..], output, b);
                var k = 0;
                for (var i = 0; i < n; i++)
                    if ((bitmap[i >> 3] >> (i & 7) & 1) != 0)
                        output[i] += exceptions[k++] << b;
                return p;
            }
            default:
            {
                int exceptionCount = input[1];
                var p = 2;
                p += UnpackHorizontal64(input[p..], output, b);
                if (input[p] == 255)
                {
                    MemoryMarshal.Cast<byte, ulong>(input.Slice(p + 1, exceptionCount * 8)).CopyTo(exceptions);
                    p += 1 + exceptionCount * 8;
                }
                else
                {
                    for (var i = 0; i < exceptionCount; i++)
                        p += ReadVarByte(input[p..], out exceptions[i]);
                }
                for (var i = 0; i < exceptionCount; i++)
                    output[input[p + i]] |= exceptions[i] << b;
                return p + exceptionCount;
            }
        }
    }

    private static int UnpackHorizontal64(ReadOnlySpan<byte> input, Span<ulong> output, int b)
    {
        var n = output.Length;
        var bytes = (n * b + 7) / 8;
        if (b == 0) { output.Clear(); return 0; }
        var mask = b == 64 ? ulong.MaxValue : (1UL << b) - 1;
        for (var i = 0; i < n; i++)
        {
            var bit = (long)i * b;
            var byteIndex = (int)(bit >> 3);
            var shift = (int)(bit & 7);
            var lo = ReadUInt64Padded(input, byteIndex, bytes) >> shift;
            if (shift + b > 64)
                lo |= (ulong)ReadBytePadded(input, byteIndex + 8, bytes) << (64 - shift);
            output[i] = lo & mask;
        }
        return bytes;
    }

    // ===================================================================== shared helpers

    /// <summary>vbxget: the stream's first value, prefix-length encoded (see seed() in om_compression.c).</summary>
    private static int ReadSeed(ReadOnlySpan<byte> input, int bits, out ulong value)
    {
        uint h = input[0];
        var bytes = 1;
        if (bits != 8)
            for (var mask = 128u; mask != 0 && (h & mask) != 0; mask >>= 1) bytes++;
        ulong v = h;
        if (bytes is 2 or 4 or 8)
        {
            v = h & (255u >> bytes);
            for (var i = 1; i < bytes; i++) v = (v << 8) | input[i];
        }
        else if (bytes > 1)
        {
            v = 0;
            if (bytes == 7)
            {
                v = (ulong)(h & 1) << 48 | (ulong)input[1] << 32 | (ulong)input[2] << 40;
                for (var i = 0; i < 4; i++) v |= (ulong)input[3 + i] << (8 * i);
            }
            else if (bytes == 6)
            {
                v = (ulong)(((h & 3) << 8) | input[1]) << 32;
                for (var i = 0; i < 4; i++) v |= (ulong)input[2 + i] << (8 * i);
            }
            else
            {
                for (var i = 1; i < bytes; i++) v |= (ulong)input[i] << (8 * (i - 1));
                if (bytes < 9) v |= (ulong)(h & (255u >> bytes)) << (8 * (bytes - 1));
            }
        }
        value = v;
        return bytes;
    }

    /// <summary>TurboVByte value (_vbget32/_vbget64). Returns bytes consumed.</summary>
    private static int ReadVarByte(ReadOnlySpan<byte> input, out ulong value)
    {
        uint x = input[0];
        if (x < 177) { value = x; return 1; }
        if (x < 241) { value = ((x - 177) << 8) + input[1] + 177u; return 2; }
        if (x < 249) { value = BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(1, 2)) + ((ulong)(x - 241) << 16) + 16561; return 3; }
        var extra = (int)(x - 249);
        var length = 3 + extra;
        ulong v = 0;
        for (var i = 0; i < length; i++) v |= (ulong)input[1 + i] << (8 * i);
        value = v;
        return 1 + length;
    }

    private static int PopCount(ReadOnlySpan<byte> bitmap, int n)
    {
        var c = 0;
        for (var i = 0; i < bitmap.Length; i++)
        {
            int bits = bitmap[i];
            if (i == bitmap.Length - 1 && (n & 7) != 0) bits &= (1 << (n & 7)) - 1;
            c += BitOperations.PopCount((uint)bits);
        }
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadUInt32Padded(ReadOnlySpan<byte> input, int index, int limit)
    {
        if (index + 4 <= limit) return BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(index, 4));
        uint v = 0;
        for (var i = 0; index + i < limit && i < 4; i++) v |= (uint)input[index + i] << (8 * i);
        return v;
    }

    private static ulong ReadUInt64Padded(ReadOnlySpan<byte> input, int index, int limit)
    {
        if (index + 8 <= limit) return BinaryPrimitives.ReadUInt64LittleEndian(input.Slice(index, 8));
        ulong v = 0;
        for (var i = 0; index + i < limit && i < 8; i++) v |= (ulong)input[index + i] << (8 * i);
        return v;
    }

    private static byte ReadBytePadded(ReadOnlySpan<byte> input, int index, int limit) => index < limit ? input[index] : (byte)0;
}
