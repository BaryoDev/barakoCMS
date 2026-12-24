using System.IO.Compression;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// Opens one <c>files/&lt;id&gt;</c> entry of an open archive as a stream that never gives more than one byte past the size the
/// manifest states, whatever the zip header says, and that fails with <see cref="TenantImportPartException"/> and nothing else.
/// </summary>
/// <remarks>
/// The size in a zip header is the file's own claim, and a compressed entry can inflate to far more than it says. The reader of a
/// file takes at most the manifest's size plus one byte and compares, so the stream never has to be trusted to end. The entry
/// name is built by the caller from a parsed id and never from a name in the archive.
/// </remarks>
internal static class TenantImportEntryOpener
{
    /// <exception cref="TenantImportPartException">There is no such entry, or it cannot be opened.</exception>
    public static Stream Open(ZipArchive archive, string path, long declaredBytes)
    {
        try
        {
            return archive.GetEntry(path) is { } entry
                ? new Bounded(entry.Open(), declaredBytes)
                : throw TenantImportPartException.Unreadable();
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            throw TenantImportPartException.Unreadable();
        }
    }

    /// <summary>A forward only read of the inner stream, ended after <c>declared + 1</c> bytes. A damaged entry is the part exception.</summary>
    private sealed class Bounded(Stream inner, long declaredBytes) : Stream
    {
        // One byte more than declared is pulled, so a larger entry is seen as larger. The top of a long is left for the sum.
        private long _room = Math.Clamp(declaredBytes, 0, long.MaxValue - 1) + 1;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var take = (int)Math.Min(buffer.Length, _room);
            if (take == 0)
            {
                return 0;
            }

            try
            {
                var read = inner.Read(buffer[..take]);
                _room -= read;
                return read;
            }
            catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or ObjectDisposedException)
            {
                throw TenantImportPartException.Unreadable();
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var take = (int)Math.Min(buffer.Length, _room);
            if (take == 0)
            {
                return 0;
            }

            try
            {
                var read = await inner.ReadAsync(buffer[..take], cancellationToken);
                _room -= read;
                return read;
            }
            catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or ObjectDisposedException)
            {
                throw TenantImportPartException.Unreadable();
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
