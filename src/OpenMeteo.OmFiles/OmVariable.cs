using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using OpenMeteo.OmFiles.Compression;

namespace OpenMeteo.OmFiles;

public sealed class OmVariable
{
    private const int LutChunkCount = 64;
    private const int ArrayHeaderSize = 40;  // OmVariableArrayV3_t
    private const int ScalarHeaderSize = 8;  // OmVariableV3_t

    private readonly IOmFileBackend _backend;
    private readonly byte[] _meta;
    private readonly bool _legacy;

    internal OmVariable(IOmFileBackend backend, byte[] meta)
    {
        _backend = backend;
        _meta = meta;
        _legacy = meta[0] == 'O' && meta[1] == 'M' && meta[2] is 1 or 2;
        if (_legacy)
        {
            DataType = OmDataType.FloatArray;
            CompressionType = meta[2] == 1 ? 0 : meta[3];
            ScaleFactor = BinaryPrimitives.ReadSingleLittleEndian(meta.AsSpan(4));
            Dimensions = [U64(8), U64(16)];
            Chunks = [U64(24), U64(32)];
            Name = string.Empty;
            return;
        }
        DataType = (OmDataType)meta[0];
        CompressionType = meta[1];
        var nameSize = BinaryPrimitives.ReadUInt16LittleEndian(meta.AsSpan(2));
        ChildCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(4));
        if (IsArray)
        {
            LutSize = U64(8);
            LutOffset = U64(16);
            var dimCount = (int)U64(24);
            ScaleFactor = BinaryPrimitives.ReadSingleLittleEndian(meta.AsSpan(32));
            AddOffset = BinaryPrimitives.ReadSingleLittleEndian(meta.AsSpan(36));
            var p = ArrayHeaderSize + 16 * ChildCount;
            Dimensions = new ulong[dimCount];
            Chunks = new ulong[dimCount];
            for (var i = 0; i < dimCount; i++)
            {
                Dimensions[i] = U64(p + 8 * i);
                Chunks[i] = U64(p + 8 * (dimCount + i));
            }
            Name = Encoding.UTF8.GetString(meta, p + 16 * dimCount, nameSize);
        }
        else
        {
            Dimensions = [];
            Chunks = [];
            var p = ScalarHeaderSize + 16 * ChildCount;
            var valueSize = DataType switch
            {
                OmDataType.None => 0,
                OmDataType.Int8 or OmDataType.UInt8 => 1,
                OmDataType.Int16 or OmDataType.UInt16 => 2,
                OmDataType.Int32 or OmDataType.UInt32 or OmDataType.Float => 4,
                OmDataType.Int64 or OmDataType.UInt64 or OmDataType.Double => 8,
                OmDataType.String => 8 + (int)U64(p),
                _ => throw new OmFileException($"Unsupported data type {DataType}."),
            };
            Name = Encoding.UTF8.GetString(meta, p + valueSize, nameSize);
        }
    }

    public string Name { get; }
    public OmDataType DataType { get; }
    public int CompressionType { get; }
    public float ScaleFactor { get; }
    public float AddOffset { get; }
    public ulong[] Dimensions { get; }
    public ulong[] Chunks { get; }
    public int ChildCount { get; }
    private ulong LutSize { get; }
    private ulong LutOffset { get; }
    public bool IsArray => DataType is >= OmDataType.Int8Array and <= OmDataType.DoubleArray;

    private ulong U64(int offset) => BinaryPrimitives.ReadUInt64LittleEndian(_meta.AsSpan(offset));

    public async Task<OmVariable> GetChildAsync(int index, CancellationToken ct = default)
    {
        if ((uint)index >= (uint)ChildCount) throw new ArgumentOutOfRangeException(nameof(index));
        var header = IsArray ? ArrayHeaderSize : ScalarHeaderSize;
        var size = U64(header + 8 * index);
        var offset = U64(header + 8 * (ChildCount + index));
        return new OmVariable(_backend, await ReadAsync(_backend, (long)offset, (int)size, ct).ConfigureAwait(false));
    }


    public async Task<OmVariable?> GetChildAsync(string name, CancellationToken ct = default)
    {
        for (var i = 0; i < ChildCount; i++)
        {
            var child = await GetChildAsync(i, ct).ConfigureAwait(false);
            if (child.Name == name) return child;
        }
        return null;
    }

    /// <summary>Read a numeric scalar attribute, e.g. <c>ReadScalar&lt;int&gt;()</c> for an Int32 variable.</summary>
    public T ReadScalar<T>() where T : unmanaged
    {
        var expected = ScalarTypeOf<T>();
        if (DataType != expected)
            throw new OmFileException($"Variable '{Name}' is {DataType}, not {expected}.");
        return MemoryMarshal.Read<T>(_meta.AsSpan(ScalarValueOffset));
    }

    /// <summary>Read a string attribute, e.g. a variable's <c>unit</c>.</summary>
    public string ReadString()
    {
        if (DataType != OmDataType.String)
            throw new OmFileException($"Variable '{Name}' is {DataType}, not String.");
        var length = (int)U64(ScalarValueOffset);
        return Encoding.UTF8.GetString(_meta, ScalarValueOffset + 8, length);
    }

    private int ScalarValueOffset => ScalarHeaderSize + 16 * ChildCount;

    private static OmDataType ScalarTypeOf<T>() =>
        typeof(T) == typeof(sbyte) ? OmDataType.Int8 :
        typeof(T) == typeof(byte) ? OmDataType.UInt8 :
        typeof(T) == typeof(short) ? OmDataType.Int16 :
        typeof(T) == typeof(ushort) ? OmDataType.UInt16 :
        typeof(T) == typeof(int) ? OmDataType.Int32 :
        typeof(T) == typeof(uint) ? OmDataType.UInt32 :
        typeof(T) == typeof(long) ? OmDataType.Int64 :
        typeof(T) == typeof(ulong) ? OmDataType.UInt64 :
        typeof(T) == typeof(float) ? OmDataType.Float :
        typeof(T) == typeof(double) ? OmDataType.Double :
        throw new NotSupportedException($"{typeof(T)} is not an OM scalar type.");

    public Task<float[]> ReadAsync(CancellationToken ct = default) => ReadAsync(new ulong[Dimensions.Length], Dimensions, ct);

    /// <summary>
    /// Read a hyper-rectangle into a row-major float array of shape <paramref name="count"/>.
    /// Like the C decoder: work out every chunk the request touches, fetch the chunk index (LUT) for
    /// them, merge neighbouring chunks into larger reads (<paramref name="ioSizeMerge"/> / <paramref name="ioSizeMax"/>),
    /// then decode each fetched block synchronously.
    /// </summary>
    public async Task<float[]> ReadAsync(ulong[] offset, ulong[] count, CancellationToken ct = default,
        int ioSizeMerge = 512, int ioSizeMax = 65536)
    {
        if (DataType != OmDataType.FloatArray || CompressionType != 0)
            throw new NotSupportedException($"Only PFOR_DELTA2D_INT16 float arrays (got {DataType}, compression {CompressionType}).");
        var plan = new ReadPlan(this, offset, count);
        var output = GC.AllocateUninitializedArray<float>(checked((int)plan.Total));
        var chunks = plan.ChunkIndices();

        // 1. Chunk index: entries chunk and chunk+1 give each chunk's byte range.
        var lut = await ReadLutAsync(chunks, plan.ChunkCount, ioSizeMerge, ct).ConfigureAwait(false);

        // 2. Merge neighbouring chunks into reads, then decode.
        var chunkBuffer = ArrayPool<short>.Shared.Rent((int)plan.MaxChunkLength);
        try
        {
            var first = 0;
            while (first < chunks.Length)
            {
                var start = lut.Start(chunks[first]);
                var end = lut.End(chunks[first]);
                var last = first;
                while (last + 1 < chunks.Length)
                {
                    var nextStart = lut.Start(chunks[last + 1]);
                    var nextEnd = lut.End(chunks[last + 1]);
                    if (nextStart - end > ioSizeMerge || nextEnd - start > ioSizeMax) break;
                    end = nextEnd;
                    last++;
                }
                var data = await ReadSliceAsync(start, (int)(end - start), ct).ConfigureAwait(false);
                for (var k = first; k <= last; k++)
                {
                    var c = chunks[k];
                    var s = (int)(lut.Start(c) - start);
                    var e = (int)(lut.End(c) - start);
                    plan.DecodeChunk(c, data.Span[s..e], chunkBuffer, output);
                }
                first = last + 1;
            }
        }
        finally
        {
            ArrayPool<short>.Shared.Return(chunkBuffer);
        }
        return output;
    }

    /// <summary>Absolute file byte range of each chunk, for the chunks a request touches.</summary>
    private sealed class ChunkLut(long firstEntry, ulong[] entries, long dataOffset)
    {
        public long Start(long chunk) => (long)entries[chunk - firstEntry] + dataOffset;
        public long End(long chunk) => (long)entries[chunk + 1 - firstEntry] + dataOffset;
    }

    private async Task<ChunkLut> ReadLutAsync(long[] chunks, long chunkCount, int ioSizeMerge, CancellationToken ct)
    {
        var firstEntry = chunks[0];
        var lastEntry = chunks[^1] + 1;
        var entries = new ulong[lastEntry - firstEntry + 1];

        if (_legacy)
        {
            // Raw uint64 per chunk = end offset relative to the data start; chunk 0 starts at 0.
            var dataStart = 40 + 8 * chunkCount;
            var from = Math.Max(firstEntry - 1, 0);
            var bytes = await ReadSliceAsync(40 + 8 * from, (int)(8 * (lastEntry - from)), ct).ConfigureAwait(false);
            CopyLegacyLut(bytes.Span, from, firstEntry, entries);
            return new ChunkLut(firstEntry, entries, dataStart);
        }

        // v3: LUT compressed in blocks of 64 entries, each lutChunkLength bytes. Fetch the block range once.
        var totalEntries = chunkCount + 1;
        var blockCount = (totalEntries - 1) / LutChunkCount + 1;
        var blockLength = (long)LutSize / blockCount;
        var firstBlock = firstEntry / LutChunkCount;
        var lastBlock = lastEntry / LutChunkCount;
        var lutBytes = await ReadSliceAsync((long)LutOffset + firstBlock * blockLength, (int)((lastBlock - firstBlock + 1) * blockLength), ct).ConfigureAwait(false);
        DecodeV3Lut(lutBytes.Span, firstBlock, lastBlock, blockLength, totalEntries, firstEntry, entries);
        return new ChunkLut(firstEntry, entries, 0);
    }

    private static void CopyLegacyLut(ReadOnlySpan<byte> bytes, long from, long firstEntry, ulong[] entries)
    {
        var raw = MemoryMarshal.Cast<byte, ulong>(bytes);
        for (var k = 0; k < entries.Length; k++)
        {
            var e = firstEntry + k;
            entries[k] = e == 0 ? 0 : raw[(int)(e - 1 - from)];
        }
    }

    private static void DecodeV3Lut(ReadOnlySpan<byte> lutBytes, long firstBlock, long lastBlock, long blockLength,
        long totalEntries, long firstEntry, ulong[] entries)
    {
        Span<ulong> decoded = stackalloc ulong[LutChunkCount];
        var lastEntry = firstEntry + entries.Length - 1;
        for (var block = firstBlock; block <= lastBlock; block++)
        {
            var n = (int)Math.Min(LutChunkCount, totalEntries - block * LutChunkCount);
            TurboPfor.DecodeDelta64(lutBytes.Slice((int)((block - firstBlock) * blockLength), (int)blockLength), decoded[..n]);
            for (var i = 0; i < n; i++)
            {
                var e = block * LutChunkCount + i;
                if (e >= firstEntry && e <= lastEntry) entries[e - firstEntry] = decoded[i];
            }
        }
    }

    /// <summary>Geometry of one read request: which chunks it touches and where each lands in the output.</summary>
    private sealed class ReadPlan
    {
        private readonly OmVariable _v;
        private readonly ulong[] _offset, _count;
        private readonly long[] _nChunks, _firstChunk, _lastChunk, _outStride;

        public ReadPlan(OmVariable v, ulong[] offset, ulong[] count)
        {
            _v = v;
            var dims = v.Dimensions.Length;
            if (offset.Length != dims || count.Length != dims) throw new ArgumentException("offset/count must match the number of dimensions.");
            _offset = offset;
            _count = count;
            _nChunks = new long[dims];
            _firstChunk = new long[dims];
            _lastChunk = new long[dims];
            _outStride = new long[dims];
            long total = 1, chunkCount = 1, maxChunk = 1;
            for (var i = dims - 1; i >= 0; i--)
            {
                if (count[i] == 0 || offset[i] + count[i] > v.Dimensions[i]) throw new ArgumentOutOfRangeException(nameof(count));
                _nChunks[i] = (long)((v.Dimensions[i] + v.Chunks[i] - 1) / v.Chunks[i]);
                _firstChunk[i] = (long)(offset[i] / v.Chunks[i]);
                _lastChunk[i] = (long)((offset[i] + count[i] - 1) / v.Chunks[i]);
                _outStride[i] = total;
                total *= (long)count[i];
                chunkCount *= _nChunks[i];
                maxChunk *= (long)v.Chunks[i];
            }
            Total = total;
            ChunkCount = chunkCount;
            MaxChunkLength = maxChunk;
        }

        public long Total { get; }
        public long ChunkCount { get; }
        public long MaxChunkLength { get; }

        /// <summary>Linear indices of the touched chunks, ascending (last dimension fastest).</summary>
        public long[] ChunkIndices()
        {
            var dims = _nChunks.Length;
            long n = 1;
            for (var i = 0; i < dims; i++) n *= _lastChunk[i] - _firstChunk[i] + 1;
            var result = new long[n];
            var coord = (long[])_firstChunk.Clone();
            for (var k = 0; k < n; k++)
            {
                long linear = 0;
                for (var i = 0; i < dims; i++) linear = linear * _nChunks[i] + coord[i];
                result[k] = linear;
                var d = dims - 1;
                while (d >= 0 && ++coord[d] > _lastChunk[d]) { coord[d] = _firstChunk[d]; d--; }
            }
            return result;
        }

        public void DecodeChunk(long linear, ReadOnlySpan<byte> compressed, short[] chunkBuffer, float[] output)
        {
            var dims = _nChunks.Length;
            Span<long> chunkLength = stackalloc long[dims];
            Span<long> chunkStride = stackalloc long[dims];
            Span<long> localStart = stackalloc long[dims];
            Span<long> localCount = stackalloc long[dims];
            Span<long> outStart = stackalloc long[dims];
            long lengthInChunk = 1;
            var rest = linear;
            for (var i = dims - 1; i >= 0; i--)
            {
                var coord = rest % _nChunks[i];
                rest /= _nChunks[i];
                var c0 = coord * (long)_v.Chunks[i];
                chunkLength[i] = Math.Min((long)_v.Chunks[i], (long)_v.Dimensions[i] - c0);
                chunkStride[i] = lengthInChunk;
                lengthInChunk *= chunkLength[i];
                var from = Math.Max(c0, (long)_offset[i]);
                var to = Math.Min(c0 + chunkLength[i], (long)(_offset[i] + _count[i]));
                localStart[i] = from - c0;
                localCount[i] = to - from;
                outStart[i] = from - (long)_offset[i];
            }

            var empty = compressed.Length == 0; // v3: all-NaN chunks are stored with zero bytes
            var values = chunkBuffer.AsSpan(0, (int)lengthInChunk);
            if (!empty)
            {
                var consumed = TurboPfor.DecodeZigzag16(compressed, values);
                if (consumed != compressed.Length) throw new OmFileException("Compressed chunk size mismatch.");
                Delta2DDecode(values, (int)chunkLength[dims - 1]);
            }

            var scale = _v.ScaleFactor;
            var add = _v.AddOffset;

            // Whole chunk wanted and it is contiguous in the output too: one conversion over everything.
            var run = (int)localCount[dims - 1];
            var mergeRows = dims - 1;
            while (mergeRows > 0 && localCount[mergeRows] == chunkLength[mergeRows] && chunkLength[mergeRows] == (long)_count[mergeRows])
            {
                mergeRows--;
                run *= (int)localCount[mergeRows];
            }
            // run now spans dimensions mergeRows..dims-1; iterate the remaining outer dimensions.
            Span<long> idx = stackalloc long[dims];
            idx.Clear();
            while (true)
            {
                long src = 0, dst = 0;
                for (var i = 0; i < dims; i++)
                {
                    var j = i < mergeRows ? idx[i] : 0;
                    src += (localStart[i] + j) * chunkStride[i];
                    dst += (outStart[i] + j) * _outStride[i];
                }
                var target = output.AsSpan((int)dst, run);
                if (empty) target.Fill(float.NaN);
                else Int16ToFloat(values.Slice((int)src, run), target, scale, add);

                var d = mergeRows - 1;
                while (d >= 0 && ++idx[d] >= localCount[d]) { idx[d] = 0; d--; }
                if (d < 0) break;
            }
        }
    }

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

    private async ValueTask<ReadOnlyMemory<byte>> ReadSliceAsync(long offset, int count, CancellationToken ct)
    {
        if (_backend is OmMemoryBackend memory)
            return memory.Data.Slice(checked((int)offset), count);
        return await ReadAsync(_backend, offset, count, ct).ConfigureAwait(false);
    }

    internal static async Task<byte[]> ReadAsync(IOmFileBackend backend, long offset, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        await backend.ReadExactlyAsync(offset, buffer, ct).ConfigureAwait(false);
        return buffer;
    }
}
