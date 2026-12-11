using System.Net.Http.Headers;
using Microsoft.Win32.SafeHandles;

namespace OpenMeteo.OmFiles;

/// <summary>
/// Where the bytes of an OM file come from. The native library never does I/O itself,
/// so a backend can be a local file, an HTTP server supporting range requests (e.g. the
/// Open-Meteo open-data bucket on S3), or an in-memory buffer.
/// </summary>
public interface IOmFileBackend : IDisposable
{
    long Length { get; }

    /// <summary>Fill <paramref name="destination"/> completely, starting at <paramref name="offset"/>.</summary>
    ValueTask ReadExactlyAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken);
}

public sealed class OmLocalFileBackend : IOmFileBackend
{
    private readonly SafeFileHandle _handle;

    public OmLocalFileBackend(string path)
    {
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous | FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(_handle);
    }

    public long Length { get; }

    public async ValueTask ReadExactlyAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        while (destination.Length > 0)
        {
            var read = await RandomAccess.ReadAsync(_handle, destination, offset, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException($"Unexpected end of file at offset {offset}.");
            offset += read;
            destination = destination[read..];
        }
    }

    public void Dispose() => _handle.Dispose();
}

public sealed class OmMemoryBackend(ReadOnlyMemory<byte> data) : IOmFileBackend
{
    internal ReadOnlyMemory<byte> Data => data;

    public long Length => data.Length;

    public ValueTask ReadExactlyAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        data.Slice(checked((int)offset), destination.Length).CopyTo(destination);
        return ValueTask.CompletedTask;
    }

    public void Dispose() { }
}

/// <summary>Reads byte ranges over HTTP. Works with S3 / CloudFront URLs such as the Open-Meteo open-data bucket.</summary>
public sealed class OmHttpBackend : IOmFileBackend
{
    private readonly HttpClient _client;
    private readonly Uri _uri;
    private readonly bool _ownsClient;

    private OmHttpBackend(HttpClient client, Uri uri, long length, bool ownsClient)
    {
        _client = client;
        _uri = uri;
        Length = length;
        _ownsClient = ownsClient;
    }

    public long Length { get; }

    public static async Task<OmHttpBackend> CreateAsync(Uri uri, HttpClient? client = null, CancellationToken cancellationToken = default)
    {
        var http = client ?? new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Head, uri);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength
            ?? throw new OmFileException($"Server did not return a Content-Length for {uri}.");
        return new OmHttpBackend(http, uri, length, ownsClient: client is null);
    }

    public async ValueTask ReadExactlyAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.Length == 0)
            return;
        using var request = new HttpRequestMessage(HttpMethod.Get, _uri);
        request.Headers.Range = new RangeHeaderValue(offset, offset + destination.Length - 1);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
            throw new OmFileException($"Expected 206 Partial Content from {_uri}, got {(int)response.StatusCode}.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await stream.ReadExactlyAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_ownsClient)
            _client.Dispose();
    }
}
