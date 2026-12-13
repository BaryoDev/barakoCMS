using System.IO.Compression;
using System.Security.Cryptography;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// What a part reader stops with. The message is one of the fixed sentences here and never holds a byte of the file, because
/// a message from a reader can reach the job queue, which stores and logs it.
/// </summary>
internal sealed class TenantImportPartException : Exception
{
    public const string TooLarge = "A part is larger than the manifest says.";
    public const string LineTooLong = "A part holds a line longer than this host reads.";
    public const string TooFewRows = "A part holds fewer rows than the job has already written.";
    public const string NotReadable = "A part could not be read.";

    private TenantImportPartException(string message) : base(message)
    {
    }

    public static TenantImportPartException Large() => new(TooLarge);

    public static TenantImportPartException Long() => new(LineTooLong);

    public static TenantImportPartException Short() => new(TooFewRows);

    public static TenantImportPartException Unreadable() => new(NotReadable);
}

/// <summary>
/// Reads one part of an open archive a line at a time. It never extracts to disk, never reads more than the size the
/// manifest states plus one byte, and refuses a line over the cap, so an entry that lies about its size or holds no line
/// break costs a bounded amount of memory and time.
/// </summary>
/// <remarks>
/// <para>
/// Rows, bytes and the SHA-256 count every byte the reader has consumed, the lines it was told to skip included, so the
/// pass that parses a part is the pass that is hashed. A line is returned as a slice that is valid until the next call.
/// The last line of a part may have no line break and is still a row.
/// </para>
/// <para>
/// The only exception it throws is <see cref="TenantImportPartException"/>. A damaged compressed entry, an I/O error and a
/// stream that was cut short are all turned into it.
/// </para>
/// </remarks>
internal sealed class TenantImportPartReader : IDisposable
{
    private const int BufferSize = 81920;
    private const byte Break = (byte)'\n';

    private readonly Stream _source;
    private readonly long _declaredBytes;
    private readonly long _maxLineBytes;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly byte[] _buffer = new byte[BufferSize];
    private byte[] _line = new byte[1024];
    private int _lineLength;
    private int _start;
    private int _end;
    private long _pulled;
    private bool _ended;

    /// <param name="source">The part's bytes. Disposed with the reader.</param>
    /// <param name="declaredBytes">The size the manifest states. The reader pulls at most one byte more than this.</param>
    /// <param name="maxLineBytes">The longest line it accepts, without its line break.</param>
    public TenantImportPartReader(Stream source, long declaredBytes, long maxLineBytes)
    {
        _source = source;
        // One byte more than declared is pulled, so the largest size that can be asked for is one below the top of a long.
        _declaredBytes = Math.Clamp(declaredBytes, 0, long.MaxValue - 1);
        _maxLineBytes = Math.Max(1, maxLineBytes);
    }

    /// <summary>Rows read or skipped so far.</summary>
    public long Rows { get; private set; }

    /// <summary>Bytes read or skipped so far, line breaks included.</summary>
    public long Bytes { get; private set; }

    /// <summary>The SHA-256 of every byte read or skipped so far, as lower case hex. Reading on does not reset it.</summary>
    public string Sha256 => Convert.ToHexStringLower(_hash.GetCurrentHash());

    /// <summary>Opens the entry at <paramref name="path"/> of an open archive.</summary>
    /// <exception cref="TenantImportPartException">There is no such entry, or it cannot be opened.</exception>
    public static TenantImportPartReader Open(ZipArchive archive, string? path, long declaredBytes, long maxLineBytes)
    {
        try
        {
            return path is not null && archive.GetEntry(path) is { } entry
                ? new TenantImportPartReader(entry.Open(), declaredBytes, maxLineBytes)
                : throw TenantImportPartException.Unreadable();
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            throw TenantImportPartException.Unreadable();
        }
    }

    /// <summary>The next line without its line break, or false at the end of the part.</summary>
    /// <exception cref="TenantImportPartException">The part is larger than declared, a line is over the cap, or the entry cannot be read.</exception>
    public bool TryRead(out ReadOnlyMemory<byte> line)
    {
        _lineLength = 0;
        while (true)
        {
            if (_start == _end && !Fill())
            {
                return Finish(out line);
            }

            var span = _buffer.AsSpan(_start, _end - _start);
            var at = span.IndexOf(Break);
            if (at < 0)
            {
                Append(span);
                Consume(span.Length, 0);
                continue;
            }

            if (_lineLength == 0)
            {
                CheckLength(at);
                line = _buffer.AsMemory(_start, at);
            }
            else
            {
                Append(span[..at]);
                line = _line.AsMemory(0, _lineLength);
            }

            Consume(at + 1, 1);
            return true;
        }
    }

    /// <summary>Reads and hashes <paramref name="rows"/> lines without returning them.</summary>
    /// <exception cref="TenantImportPartException">The part ends before that many rows, or any case <see cref="TryRead"/> throws for.</exception>
    public void Skip(long rows)
    {
        for (long i = 0; i < rows; i++)
        {
            if (!TryRead(out _))
            {
                throw TenantImportPartException.Short();
            }
        }
    }

    public void Dispose()
    {
        _source.Dispose();
        _hash.Dispose();
    }

    private bool Finish(out ReadOnlyMemory<byte> line)
    {
        if (_lineLength == 0)
        {
            line = default;
            return false;
        }

        // The last line has no line break.
        line = _line.AsMemory(0, _lineLength);
        Rows++;
        return true;
    }

    /// <summary>Fills the buffer from the source, never pulling more than the declared size plus one byte. False at the end.</summary>
    private bool Fill()
    {
        if (_ended)
        {
            return false;
        }

        var room = _declaredBytes + 1 - _pulled;
        int read;
        try
        {
            read = _source.Read(_buffer, 0, (int)Math.Min(_buffer.Length, room));
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or ObjectDisposedException)
        {
            throw TenantImportPartException.Unreadable();
        }

        _pulled += read;
        if (_pulled > _declaredBytes)
        {
            throw TenantImportPartException.Large();
        }

        if (read == 0)
        {
            _ended = true;
            return false;
        }

        _start = 0;
        _end = read;
        return true;
    }

    private void CheckLength(long length)
    {
        if (length > _maxLineBytes)
        {
            throw TenantImportPartException.Long();
        }
    }

    /// <summary>Adds a piece of a line that continues past the buffer, refusing it as soon as the line is over the cap.</summary>
    private void Append(ReadOnlySpan<byte> piece)
    {
        CheckLength((long)_lineLength + piece.Length);
        if (_lineLength + piece.Length > _line.Length)
        {
            Array.Resize(ref _line, (int)Math.Min(_maxLineBytes, Math.Max((long)_line.Length * 2, (long)_lineLength + piece.Length)));
        }

        piece.CopyTo(_line.AsSpan(_lineLength));
        _lineLength += piece.Length;
    }

    /// <summary>Counts and hashes <paramref name="count"/> bytes of the buffer as read, and a row when <paramref name="rows"/> is 1.</summary>
    private void Consume(int count, int rows)
    {
        _hash.AppendData(_buffer, _start, count);
        _start += count;
        Bytes += count;
        Rows += rows;
    }
}
