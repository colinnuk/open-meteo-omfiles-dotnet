using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace OpenMeteo.OmFiles;

/// <summary>
/// Reads Open-Meteo OM files in pure C#: locally, from memory, or over HTTP range requests
/// (e.g. the Open-Meteo open-data bucket on S3), fetching only the chunks a read touches.
/// Supports v3 and legacy (v1/v2) files, and float arrays compressed with PFOR_DELTA2D_INT16
/// (values scaled to 16-bit integers), PFOR_DELTA2D (values scaled to 32-bit integers) or FPX_XOR2D
/// (lossless floats).
/// <code>
/// using var file = await OmFileReader.OpenUrlAsync(new Uri("https://openmeteo.s3.amazonaws.com/data/dwd_icon/temperature_2m/chunk_1850.om"));
/// float[] series = await file.Root.ReadAsync([2_000_000, 0], [1, 253]);
/// </code>
/// </summary>
public sealed class OmFileReader : IDisposable
{
    private readonly IOmFileBackend _backend;

    private OmFileReader(IOmFileBackend backend, OmVariable root)
    {
        _backend = backend;
        Root = root;
    }

    public OmVariable Root { get; }

    public static async Task<OmFileReader> OpenAsync(IOmFileBackend backend, CancellationToken ct = default)
    {
        const int trailerSize = 24;
        if (backend.Length >= trailerSize)
        {
            var trailer = await OmVariable.ReadAsync(backend, backend.Length - trailerSize, trailerSize, ct).ConfigureAwait(false);
            if (trailer[0] == 'O' && trailer[1] == 'M' && trailer[2] == 3)
            {
                var offset = BinaryPrimitives.ReadUInt64LittleEndian(trailer.AsSpan(8));
                var size = BinaryPrimitives.ReadUInt64LittleEndian(trailer.AsSpan(16));
                var meta = await OmVariable.ReadAsync(backend, (long)offset, (int)size, ct).ConfigureAwait(false);
                return new OmFileReader(backend, new OmVariable(backend, meta));
            }
        }
        const int headerSize = 40;
        if (backend.Length < headerSize)
            throw new OmFileException("Not an Open-Meteo OM file.");
        var header = await OmVariable.ReadAsync(backend, 0, headerSize, ct).ConfigureAwait(false);
        if (header[0] != 'O' || header[1] != 'M' || header[2] is not (1 or 2))
            throw new OmFileException("Not an Open-Meteo OM file.");
        return new OmFileReader(backend, new OmVariable(backend, header));
    }

    public static Task<OmFileReader> OpenFileAsync(string path, CancellationToken ct = default)
        => OpenAsync(new OmLocalFileBackend(path), ct);

    public static async Task<OmFileReader> OpenUrlAsync(Uri uri, HttpClient? client = null, CancellationToken ct = default)
        => await OpenAsync(await OmHttpBackend.CreateAsync(uri, client, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public void Dispose() => _backend.Dispose();
}
