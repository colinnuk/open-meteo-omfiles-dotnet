using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace OpenMeteo.OmFiles.Compression;

/// <summary>
/// What differs between compression types when a chunk is read. <see cref="OmVariable"/> does the rest: chunk index,
/// merged reads and chunk geometry. Implement it as a struct, so that the JIT compiles the read path separately for
/// each format and inlines these calls.
/// </summary>
/// <typeparam name="TStored">A value as it is held in the chunk buffer, before <see cref="CopyToOutput"/>.</typeparam>
internal interface IChunkFormat<TStored> where TStored : unmanaged
{
    /// <summary>Decode a chunk's stream into <paramref name="values"/>. Returns bytes consumed.</summary>
    int DecodeStream(ReadOnlySpan<byte> compressed, Span<TStored> values);

    /// <summary>Undo the filter between each row of a decoded chunk and the row before it, in place.</summary>
    void UndoRowFilter(Span<TStored> values, int rowLength);

    /// <summary>Convert a run of decoded values to the floats the caller gets.</summary>
    void CopyToOutput(ReadOnlySpan<TStored> values, Span<float> output);
}

/// <summary>Compression type 0, PFOR_DELTA2D_INT16: floats scaled to 16-bit integers.</summary>
internal readonly struct PforDelta2DInt16(float scale, float add) : IChunkFormat<short>
{
    public int DecodeStream(ReadOnlySpan<byte> compressed, Span<short> values) => TurboPfor.DecodeZigzag16(compressed, values);

    public void UndoRowFilter(Span<short> values, int rowLength) => Delta2DDecode(values, rowLength);

    public void CopyToOutput(ReadOnlySpan<short> values, Span<float> output) => Int16ToFloat(values, output, scale, add);

    /// <summary>delta2d_decode16: each row of the chunk was stored as a difference to the previous row.</summary>
    private static void Delta2DDecode(Span<short> values, int rowLength)
    {
        for (var row = rowLength; row + rowLength <= values.Length; row += rowLength)
        {
            var prev = values.Slice(row - rowLength, rowLength);
            var cur = values.Slice(row, rowLength);
            var i = 0;
            if (Vector.IsHardwareAccelerated)
            {
                var w = Vector<short>.Count;
                for (; i + w <= rowLength; i += w)
                    (new Vector<short>(cur[i..]) + new Vector<short>(prev[i..])).CopyTo(cur[i..]);
            }
            for (; i < rowLength; i++) cur[i] += prev[i];
        }
    }

    /// <summary>
    /// om_common_copy_int16_to_float: v == INT16_MAX ? NaN : (float)v / scale - add. Same operations in the
    /// same order (a true division, not a multiply by 1/scale), so results stay bit-identical to C.
    /// </summary>
    private static void Int16ToFloat(ReadOnlySpan<short> src, Span<float> dst, float scale, float add)
    {
        var i = 0;
        ref var s = ref MemoryMarshal.GetReference(src);
        ref var d = ref MemoryMarshal.GetReference(dst);
        if (Vector256.IsHardwareAccelerated)
        {
            var vScale = Vector256.Create(scale);
            var vAdd = Vector256.Create(add);
            var nan = Vector256.Create(float.NaN);
            var missing = Vector256.Create((int)short.MaxValue);
            for (; i + 8 <= src.Length; i += 8)
            {
                var wide = Vector256.WidenLower(Vector128.LoadUnsafe(ref s, (nuint)i).ToVector256Unsafe());
                var f = Vector256.ConvertToSingle(wide) / vScale - vAdd;
                Vector256.ConditionalSelect(Vector256.Equals(wide, missing).AsSingle(), nan, f).StoreUnsafe(ref d, (nuint)i);
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            var vScale = Vector128.Create(scale);
            var vAdd = Vector128.Create(add);
            var nan = Vector128.Create(float.NaN);
            var missing = Vector128.Create((int)short.MaxValue);
            for (; i + 4 <= src.Length; i += 4)
            {
                var wide = Vector128.WidenLower(Vector128.LoadUnsafe(ref s, (nuint)i));
                var f = Vector128.ConvertToSingle(wide) / vScale - vAdd;
                Vector128.ConditionalSelect(Vector128.Equals(wide, missing).AsSingle(), nan, f).StoreUnsafe(ref d, (nuint)i);
            }
        }
        for (; i < src.Length; i++)
        {
            var v = Unsafe.Add(ref s, i);
            Unsafe.Add(ref d, i) = v == short.MaxValue ? float.NaN : (float)v / scale - add;
        }
    }
}

/// <summary>Compression type 1, FPX_XOR2D: lossless floats, held as their bits.</summary>
internal readonly struct FpxXor2D : IChunkFormat<uint>
{
    public int DecodeStream(ReadOnlySpan<byte> compressed, Span<uint> values) => TurboPfor.DecodeXor32(compressed, values);

    public void UndoRowFilter(Span<uint> values, int rowLength) => Delta2DDecodeXor(values, rowLength);

    public void CopyToOutput(ReadOnlySpan<uint> values, Span<float> output) => MemoryMarshal.Cast<uint, float>(values).CopyTo(output);

    /// <summary>delta2d_decode_xor: each row of the chunk was stored XORed with the previous row.</summary>
    private static void Delta2DDecodeXor(Span<uint> values, int rowLength)
    {
        for (var row = rowLength; row + rowLength <= values.Length; row += rowLength)
        {
            var prev = values.Slice(row - rowLength, rowLength);
            var cur = values.Slice(row, rowLength);
            var i = 0;
            if (Vector.IsHardwareAccelerated)
            {
                var w = Vector<uint>.Count;
                for (; i + w <= rowLength; i += w)
                    (new Vector<uint>(cur[i..]) ^ new Vector<uint>(prev[i..])).CopyTo(cur[i..]);
            }
            for (; i < rowLength; i++) cur[i] ^= prev[i];
        }
    }
}

/// <summary>Compression type 2, PFOR_DELTA2D: floats scaled to 32-bit integers.</summary>
internal readonly struct PforDelta2D(float scale, float add) : IChunkFormat<int>
{
    public int DecodeStream(ReadOnlySpan<byte> compressed, Span<int> values) => TurboPfor.DecodeZigzag32(compressed, values);

    public void UndoRowFilter(Span<int> values, int rowLength) => Delta2DDecode(values, rowLength);

    public void CopyToOutput(ReadOnlySpan<int> values, Span<float> output) => Int32ToFloat(values, output, scale, add);

    /// <summary>delta2d_decode32: each row of the chunk was stored as a difference to the previous row, wrapping at 32 bits.</summary>
    private static void Delta2DDecode(Span<int> values, int rowLength)
    {
        for (var row = rowLength; row + rowLength <= values.Length; row += rowLength)
        {
            var prev = values.Slice(row - rowLength, rowLength);
            var cur = values.Slice(row, rowLength);
            var i = 0;
            if (Vector.IsHardwareAccelerated)
            {
                var w = Vector<int>.Count;
                for (; i + w <= rowLength; i += w)
                    (new Vector<int>(cur[i..]) + new Vector<int>(prev[i..])).CopyTo(cur[i..]);
            }
            for (; i < rowLength; i++) cur[i] += prev[i];
        }
    }

    /// <summary>
    /// om_common_copy_int32_to_float: v == INT32_MAX ? NaN : (float)v / scale - add, in C's order. The missing test is
    /// on the integer, because the largest valid ones round to the same float as INT32_MAX.
    /// </summary>
    private static void Int32ToFloat(ReadOnlySpan<int> src, Span<float> dst, float scale, float add)
    {
        var i = 0;
        ref var s = ref MemoryMarshal.GetReference(src);
        ref var d = ref MemoryMarshal.GetReference(dst);
        if (Vector256.IsHardwareAccelerated)
        {
            var vScale = Vector256.Create(scale);
            var vAdd = Vector256.Create(add);
            var nan = Vector256.Create(float.NaN);
            var missing = Vector256.Create(int.MaxValue);
            for (; i + 8 <= src.Length; i += 8)
            {
                var v = Vector256.LoadUnsafe(ref s, (nuint)i);
                var f = Vector256.ConvertToSingle(v) / vScale - vAdd;
                Vector256.ConditionalSelect(Vector256.Equals(v, missing).AsSingle(), nan, f).StoreUnsafe(ref d, (nuint)i);
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            var vScale = Vector128.Create(scale);
            var vAdd = Vector128.Create(add);
            var nan = Vector128.Create(float.NaN);
            var missing = Vector128.Create(int.MaxValue);
            for (; i + 4 <= src.Length; i += 4)
            {
                var v = Vector128.LoadUnsafe(ref s, (nuint)i);
                var f = Vector128.ConvertToSingle(v) / vScale - vAdd;
                Vector128.ConditionalSelect(Vector128.Equals(v, missing).AsSingle(), nan, f).StoreUnsafe(ref d, (nuint)i);
            }
        }
        for (; i < src.Length; i++)
        {
            var v = Unsafe.Add(ref s, i);
            Unsafe.Add(ref d, i) = v == int.MaxValue ? float.NaN : (float)v / scale - add;
        }
    }
}
