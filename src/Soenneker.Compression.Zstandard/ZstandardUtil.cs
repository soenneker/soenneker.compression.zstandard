using Soenneker.Extensions.ValueTask;
using Soenneker.Compression.Zstandard.Abstract;
using System.IO;
using System.IO.Compression;
using System;
using System.Buffers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;
using Soenneker.Utils.File.Abstract;

namespace Soenneker.Compression.Zstandard;

public sealed class ZstandardUtil : IZstandardUtil
{
    private readonly IFileUtil _fileUtil;
    private const int _maxChunkSize = 1024 * 1024;

    private static int GetChunkSize(long length) => (int)Math.Clamp(length, 16 * 1024, _maxChunkSize);

    private static readonly ZstandardCompressionOptions _defaultOptions = new() { Quality = 3, AppendChecksum = true };

    // Limit retained native workspaces to one per common quality and small input sizes.
    private const int _maxReusableInput = 128 * 1024;
    private static ZstandardDecoder? _decoder;
    private static readonly ZstandardEncoder?[] _encoders = new ZstandardEncoder?[6];

    private static ZstandardCompressionOptions GetOptions(int compressionLevel)
    {
        if (compressionLevel == 3)
            return _defaultOptions;

        ArgumentOutOfRangeException.ThrowIfLessThan(compressionLevel, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(compressionLevel, 22);
        return new ZstandardCompressionOptions { Quality = compressionLevel, AppendChecksum = true };
    }

    public ZstandardUtil(IFileUtil fileUtil)
    {
        _fileUtil = fileUtil;
    }

    public int GetMaxCompressedLength(int sourceLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sourceLength);
        return checked((int)ZstandardEncoder.GetMaxCompressedLength(sourceLength));
    }

    public byte[] Compress(string value, int compressionLevel = 3)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        byte[]? rented = null;
        Span<byte> utf8 = byteCount <= 1024 ? stackalloc byte[byteCount] : (rented = ArrayPool<byte>.Shared.Rent(byteCount)).AsSpan(0, byteCount);
        try
        {
            Encoding.UTF8.GetBytes(value, utf8);
            return Compress(utf8, compressionLevel);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public byte[] Compress(ReadOnlySpan<byte> source, int compressionLevel = 3)
    {
        int max = GetMaxCompressedLength(source.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(max);

        try
        {
            if (!TryCompress(source, rented.AsSpan(0, max), out int written, compressionLevel))
                throw new InvalidOperationException("Destination capacity was insufficient for compression output.");

            return rented.AsSpan(0, written).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public bool TryCompress(string value, Span<byte> destination, out int written, int compressionLevel = 3)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        byte[]? rented = null;
        Span<byte> utf8 = byteCount <= 1024 ? stackalloc byte[byteCount] : (rented = ArrayPool<byte>.Shared.Rent(byteCount)).AsSpan(0, byteCount);
        try
        {
            Encoding.UTF8.GetBytes(value, utf8);
            return TryCompress(utf8, destination, out written, compressionLevel);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int written, int compressionLevel = 3)
    {
        bool cache = source.Length <= _maxReusableInput && compressionLevel is >= 1 and <= 6;
        ZstandardEncoder? encoder = cache ? Interlocked.Exchange(ref _encoders[compressionLevel - 1], null) : null;
        encoder ??= new ZstandardEncoder(GetOptions(compressionLevel));
        try
        {
            encoder.SetSourceLength(source.Length);
            OperationStatus status = encoder.Compress(source, destination, out int consumed, out written, isFinalBlock: true);
            if (status == OperationStatus.Done && consumed == source.Length)
            {
                if (cache)
                {
                    encoder.Reset();
                    if (Interlocked.CompareExchange(ref _encoders[compressionLevel - 1], encoder, null) == null)
                        encoder = null;
                }
                return true;
            }

            written = 0;
            if (status == OperationStatus.DestinationTooSmall)
                return false;

            throw new InvalidOperationException("Zstandard compression did not complete.");
        }
        finally
        {
            encoder?.Dispose();
        }
    }

    // A frame declares its content size when either the size flag or single-segment bit is set.
    // Cap speculative allocations because the header is untrusted and the estimate may span frames.
    private static bool TryGetSmallLength(ReadOnlySpan<byte> compressed, out int size)
    {
        if (compressed.Length >= 5 && (compressed[4] & 0xE0) != 0 &&
            ZstandardDecoder.TryGetMaxDecompressedLength(compressed, out long length) && length is > 0 and <= 1024 * 1024)
        {
            size = (int)length;
            return true;
        }

        size = 0;
        return false;
    }

    public string DecompressToString(ReadOnlySpan<byte> compressed)
    {
        if (TryGetSmallLength(compressed, out int length))
        {
            byte[] temporary = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                if (ZstandardDecoder.TryDecompress(compressed, temporary, out int written))
                    return Encoding.UTF8.GetString(temporary, 0, written);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temporary);
            }
        }

        return Decompress(compressed, static bytes => Encoding.UTF8.GetString(bytes));
    }

    public byte[] Decompress(ReadOnlySpan<byte> compressed)
    {
        if (TryGetSmallLength(compressed, out int length))
        {
            byte[] output = GC.AllocateUninitializedArray<byte>(length);
            if (ZstandardDecoder.TryDecompress(compressed, output, out int written))
                return written == length ? output : output.AsSpan(0, written).ToArray();
        }

        return Decompress(compressed, static bytes => bytes.ToArray());
    }

    private static TResult Decompress<TResult>(ReadOnlySpan<byte> compressed, Func<ReadOnlySpan<byte>, TResult> materialize)
    {
        if (compressed.IsEmpty)
            return materialize([]);

        using var decoder = new ZstandardDecoder();
        int total = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (true)
            {
                OperationStatus status = decoder.Decompress(compressed, buffer.AsSpan(total), out int consumed, out int written);
                compressed = compressed[consumed..];
                total += written;
                if (status == OperationStatus.Done && compressed.IsEmpty)
                    return materialize(buffer.AsSpan(0, total));

                if (total == buffer.Length)
                {
                    if (total == Array.MaxLength)
                        throw new IOException("Decompressed data exceeds the maximum array length.");

                    byte[] larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(2L * total, Array.MaxLength));
                    buffer.CopyTo(larger, 0);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }

                if (status == OperationStatus.Done)
                    decoder.Reset();
                else if (status == OperationStatus.InvalidData ||
                         status == OperationStatus.NeedMoreData && compressed.IsEmpty ||
                         consumed == 0 && written == 0)
                {
                    throw new InvalidDataException("Invalid or truncated Zstandard frame.");
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination)
    {
        if (!TryDecompress(compressed, destination, out _))
            throw new InvalidOperationException("Destination capacity is insufficient for decompressed output.");
    }

    public bool TryDecompress(ReadOnlySpan<byte> compressed, Span<byte> destination, out int written)
    {
        written = 0;
        if (compressed.IsEmpty)
            return true;

        // Single-segment frames have a window bounded by the decoded size.
        bool cache = compressed.Length is >= 5 and <= _maxReusableInput && (compressed[4] & 0x20) != 0;
        ZstandardDecoder? decoder = cache ? Interlocked.Exchange(ref _decoder, null) : null;
        decoder ??= new ZstandardDecoder();
        try
        {
            Span<byte> overflow = stackalloc byte[1];
            var total = 0;
            while (true)
            {
                // A nonempty scratch span lets the decoder consume checksums and empty frames
                // even when the caller's destination is exactly full.
                bool full = destination.IsEmpty;
                OperationStatus status = decoder.Decompress(compressed, full ? overflow : destination, out int consumed, out int count);
                if (status == OperationStatus.InvalidData)
                    throw new InvalidDataException("Invalid Zstandard frame.");
                if (full && count != 0)
                    return false;

                compressed = compressed[consumed..];
                destination = destination[count..];
                total += count;
                if (status == OperationStatus.Done)
                {
                    if (compressed.IsEmpty)
                    {
                        if (cache && total <= _maxReusableInput)
                        {
                            decoder.Reset();
                            if (Interlocked.CompareExchange(ref _decoder, decoder, null) == null)
                                decoder = null;
                        }
                        written = total;
                        return true;
                    }
                    cache = false;
                    decoder.Reset();
                }
                else if (status == OperationStatus.NeedMoreData && compressed.IsEmpty || consumed == 0 && count == 0)
                {
                    throw new InvalidDataException("Invalid or truncated Zstandard frame.");
                }
            }
        }
        finally
        {
            decoder?.Dispose();
        }
    }

    public async ValueTask CompressFile(string sourceFilePath, string destinationFilePath, int compressionLevel = 3, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ZstandardCompressionOptions options = GetOptions(compressionLevel);
        await _fileUtil.WriteAtomically(destinationFilePath, async (destination, token) =>
        {
            await using FileStream source = _fileUtil.OpenRead(sourceFilePath, log: false);
            using var encoder = new ZstandardEncoder(options);
            long remaining = source.Length;
            encoder.SetSourceLength(remaining);
            int chunkSize = GetChunkSize(remaining);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(2 * chunkSize);
            try
            {
                do
                {
                    int count = (int)Math.Min(remaining, chunkSize);
                    await source.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    remaining -= count;
                    int start = 0;
                    while (true)
                    {
                        OperationStatus status = encoder.Compress(buffer.AsSpan(start, count - start), buffer.AsSpan(chunkSize),
                            out int consumed, out int written, isFinalBlock: remaining == 0);
                        start += consumed;
                        if (status == OperationStatus.InvalidData)
                            throw new InvalidOperationException("Invalid Zstandard compression input.");
                        if (written != 0)
                            await destination.WriteAsync(buffer.AsMemory(chunkSize, written), token).ConfigureAwait(false);

                        if (start == count && (remaining != 0 || status == OperationStatus.Done))
                            break;
                        if (consumed == 0 && written == 0)
                            throw new InvalidOperationException("Zstandard compression did not complete.");
                    }
                } while (remaining > 0);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }, log: false, cancellationToken).NoSync();
    }

    public async ValueTask DecompressFile(string sourceFilePath, string destinationFilePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _fileUtil.WriteAtomically(destinationFilePath, async (destination, token) =>
        {
            await using FileStream source = _fileUtil.OpenRead(sourceFilePath, log: false);
            using var decoder = new ZstandardDecoder();
            // Small frames can expand into many blocks. Leave room for at least one full block.
            int chunkSize = Math.Max(128 * 1024, GetChunkSize(source.Length));
            byte[] buffer = ArrayPool<byte>.Shared.Rent(2 * chunkSize);
            try
            {
                bool frameComplete = true;
                while (true)
                {
                    int count = await source.ReadAsync(buffer.AsMemory(0, chunkSize), token).ConfigureAwait(false);
                    if (count == 0)
                    {
                        if (!frameComplete)
                            throw new InvalidDataException("Truncated Zstandard frame.");
                        return;
                    }

                    int start = 0;
                    do
                    {
                        OperationStatus status = decoder.Decompress(buffer.AsSpan(start, count - start), buffer.AsSpan(chunkSize),
                            out int consumed, out int written);
                        if (status == OperationStatus.InvalidData ||
                            consumed == 0 && written == 0 && (start != count || status != OperationStatus.NeedMoreData))
                            throw new InvalidDataException("Invalid Zstandard frame.");

                        start += consumed;
                        if (written != 0)
                            await destination.WriteAsync(buffer.AsMemory(chunkSize, written), token).ConfigureAwait(false);

                        frameComplete = status == OperationStatus.Done;
                        if (frameComplete)
                            decoder.Reset();
                        if (start == count && status != OperationStatus.DestinationTooSmall)
                            break;
                    } while (true);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }, log: false, cancellationToken).NoSync();
    }
}
