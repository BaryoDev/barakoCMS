using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using barakoCMS.Features.Tenants.Imports;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The reader that reads one part of an import archive a line at a time (#897). It is bounded by what the manifest
/// declares, so each rule is tested by an archive that breaks it, and the thrown message is checked for file text.
/// </summary>
public class TenantImportPartReaderTests
{
    private const string Marker = "marker-secret-7741";
    private const string Part = "data/example/part-0001.ndjson";

    /// <summary>Serves a byte array in small pieces and counts what it served, so a test can say how far the reader pulled.</summary>
    private sealed class Counting(byte[] data, int piece = int.MaxValue) : Stream
    {
        private int _at;

        public long Served { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _at; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, piece), data.Length - _at);
            Array.Copy(data, _at, buffer, offset, n);
            _at += n;
            Served += n;
            return n;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Failing : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException($"disk said {Marker}");
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] Lines(params string[] lines) => Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n")));

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static List<string> ReadAll(TenantImportPartReader reader)
    {
        var read = new List<string>();
        while (reader.TryRead(out var line))
        {
            read.Add(Encoding.UTF8.GetString(line.Span));
        }

        return read;
    }

    [Fact]
    public void The_reader_pulls_no_more_than_the_declared_size_plus_one_byte()
    {
        var data = Lines(Enumerable.Range(0, 5000).Select(i => $"row-{i}").ToArray());
        var source = new Counting(data);
        using var reader = new TenantImportPartReader(source, declaredBytes: 100, maxLineBytes: 1000);

        var act = () => reader.TryRead(out _);

        act.Should().Throw<TenantImportPartException>().Which.Message.Should().Be(TenantImportPartException.TooLarge);
        data.Length.Should().BeGreaterThan(1000);
        source.Served.Should().Be(101, "the reader asks for one byte more than the manifest declares, and no more");
    }

    [Fact]
    public void A_part_that_is_exactly_its_declared_size_is_read_to_the_end()
    {
        var data = Lines("one", "two", "three");
        var source = new Counting(data);
        using var reader = new TenantImportPartReader(source, data.Length, 1000);

        ReadAll(reader).Should().Equal("one", "two", "three");

        reader.Rows.Should().Be(3);
        reader.Bytes.Should().Be(data.Length);
        source.Served.Should().Be(data.Length);
    }

    [Fact]
    public void An_entry_whose_real_size_is_above_its_declared_size_is_stopped()
    {
        var data = Lines(Enumerable.Range(0, 400).Select(i => $"row-{i}").ToArray());
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry(Part).Open();
            entry.Write(data);
        }

        memory.Position = 0;
        using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
        using var reader = TenantImportPartReader.Open(archive, Part, declaredBytes: 10, maxLineBytes: 1000);

        var act = () => ReadAll(reader);

        act.Should().Throw<TenantImportPartException>().Which.Message.Should().Be(TenantImportPartException.TooLarge);
    }

    [Fact]
    public void A_part_read_from_a_real_zip_entry_gives_its_rows_and_a_missing_entry_is_a_fixed_refusal()
    {
        var data = Lines("a", "bb", "ccc");
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry(Part).Open();
            entry.Write(data);
        }

        memory.Position = 0;
        using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
        using (var reader = TenantImportPartReader.Open(archive, Part, data.Length, 1000))
        {
            ReadAll(reader).Should().Equal("a", "bb", "ccc");
            reader.Sha256.Should().Be(Sha(data));
        }

        var missing = () => TenantImportPartReader.Open(archive, "data/other/part-0001.ndjson", data.Length, 1000);
        missing.Should().Throw<TenantImportPartException>().Which.Message.Should().Be(TenantImportPartException.NotReadable);
    }

    [Fact]
    public void A_line_over_the_cap_is_refused_and_a_line_at_the_cap_is_read()
    {
        var atCap = Lines("1234", "56");
        using (var reader = new TenantImportPartReader(new Counting(atCap), atCap.Length, maxLineBytes: 4))
        {
            ReadAll(reader).Should().Equal("1234", "56");
        }

        var over = Lines("12345", "56");
        using var refused = new TenantImportPartReader(new Counting(over), over.Length, maxLineBytes: 4);
        var act = () => ReadAll(refused);
        act.Should().Throw<TenantImportPartException>().Which.Message.Should().Be(TenantImportPartException.LineTooLong);
    }

    [Fact]
    public void A_line_with_no_break_is_refused_after_the_cap_and_not_after_the_whole_part()
    {
        var data = Encoding.UTF8.GetBytes(new string('x', 5_000_000));
        var source = new Counting(data, piece: 1000);
        using var reader = new TenantImportPartReader(source, data.Length, maxLineBytes: 100_000);

        var act = () => reader.TryRead(out _);

        act.Should().Throw<TenantImportPartException>().Which.Message.Should().Be(TenantImportPartException.LineTooLong);
        source.Served.Should().BeLessThan(300_000, "a part with no line break costs the cap in memory and time, not the part");
    }

    [Fact]
    public void Rows_bytes_and_hash_come_from_the_one_pass_that_parses()
    {
        // A line longer than the buffer, one that spans two reads of five bytes, and a last line with no break.
        var long1 = new string('a', 100_000);
        var data = Encoding.UTF8.GetBytes($"{long1}\nshort\n\nlast-without-a-break");
        using var reader = new TenantImportPartReader(new Counting(data, piece: 5), data.Length, 200_000);

        var read = ReadAll(reader);

        read.Should().Equal(long1, "short", "", "last-without-a-break");
        reader.Rows.Should().Be(4);
        reader.Bytes.Should().Be(data.Length);
        reader.Sha256.Should().Be(Sha(data));
        reader.TryRead(out _).Should().BeFalse("the end stays the end");
        reader.Rows.Should().Be(4);
    }

    [Fact]
    public void Skipped_rows_are_counted_and_hashed_so_the_hash_is_of_the_whole_part()
    {
        var data = Lines("one", "two", "three", "four");
        using var reader = new TenantImportPartReader(new Counting(data, piece: 3), data.Length, 1000);

        reader.Skip(2);
        reader.Rows.Should().Be(2);
        reader.Bytes.Should().Be("one\ntwo\n".Length);
        var rest = ReadAll(reader);

        rest.Should().Equal("three", "four");
        reader.Rows.Should().Be(4);
        reader.Bytes.Should().Be(data.Length);
        reader.Sha256.Should().Be(Sha(data), "a resumed pass hashes the rows it skipped");
    }

    [Fact]
    public void Skipping_past_the_end_is_a_fixed_refusal()
    {
        var data = Lines("one", "two");
        using var reader = new TenantImportPartReader(new Counting(data), data.Length, 1000);

        var act = () => reader.Skip(3);

        act.Should().Throw<TenantImportPartException>().Which.Message.Should().Be(TenantImportPartException.TooFewRows);
    }

    [Fact]
    public void The_last_line_of_a_part_with_no_line_break_is_a_row()
    {
        var data = Encoding.UTF8.GetBytes("one\ntwo");
        using var reader = new TenantImportPartReader(new Counting(data), data.Length, 1000);

        ReadAll(reader).Should().Equal("one", "two");

        reader.Rows.Should().Be(2);
        reader.Bytes.Should().Be(7);
    }

    private static byte[] ZipOf(byte[] data)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry(Part, CompressionLevel.Optimal).Open();
            entry.Write(data);
        }

        return memory.ToArray();
    }

    [Fact]
    public void An_entry_with_a_compression_method_this_host_cannot_open_is_a_fixed_refusal_from_Open()
    {
        var bytes = ZipOf(Lines(Enumerable.Range(0, 400).Select(i => $"row-{i}").ToArray()));
        // The central directory header holds the method the reader trusts: 99 is AES, which is not supported.
        var central = bytes.AsSpan().LastIndexOf(new byte[] { 0x50, 0x4b, 0x01, 0x02 });
        central.Should().BeGreaterThan(0);
        bytes[central + 10] = 99;
        bytes[central + 11] = 0;

        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var open = () => TenantImportPartReader.Open(archive, Part, 100_000, 1000);

        open.Should().Throw<TenantImportPartException>().Which.Message.Should().Be(TenantImportPartException.NotReadable);
    }

    [Fact]
    public void An_entry_with_damaged_compressed_data_is_a_fixed_refusal_from_TryRead_and_not_the_framework_error()
    {
        var bytes = ZipOf(Lines(Enumerable.Range(0, 400).Select(i => $"row-{i}").ToArray()));
        // The compressed data starts after the local header: 30 bytes, the name and the extra field. A first byte of 0xFF
        // is a final block of the reserved type, which no inflater accepts.
        var start = 30 + BitConverter.ToUInt16(bytes, 26) + BitConverter.ToUInt16(bytes, 28);
        bytes[start] = 0xFF;

        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        using var reader = TenantImportPartReader.Open(archive, Part, 100_000, 1000);
        var read = () => ReadAll(reader);

        var thrown = read.Should().Throw<TenantImportPartException>().Which;
        thrown.Message.Should().Be(TenantImportPartException.NotReadable);
        thrown.InnerException.Should().BeNull();
    }

    [Fact]
    public void A_null_part_path_is_unreadable_and_the_largest_declared_size_does_not_overflow()
    {
        using var empty = new ZipArchive(new MemoryStream(ZipOf([])), ZipArchiveMode.Read);

        var nothing = () => TenantImportPartReader.Open(empty, null, 10, 1000);
        nothing.Should().Throw<TenantImportPartException>().Which.Message.Should().Be(TenantImportPartException.NotReadable);

        var data = Lines("a", "b");
        using var reader = new TenantImportPartReader(new Counting(data), long.MaxValue, 1000);
        ReadAll(reader).Should().Equal("a", "b");
    }

    [Fact]
    public void The_thrown_message_holds_no_file_text()
    {
        var cases = new List<Action>
        {
            // Over the declared size, with the marker in the line.
            () => new TenantImportPartReader(new Counting(Lines($"{Marker}-{Marker}-{Marker}")), 5, 1000).TryRead(out _),
            // Over the line cap.
            () => new TenantImportPartReader(new Counting(Lines($"{Marker}-{Marker}")), 1000, 5).TryRead(out _),
            // Fewer rows than were written.
            () => new TenantImportPartReader(new Counting(Lines(Marker)), 1000, 1000).Skip(9),
            // The stream itself says the marker.
            () => new TenantImportPartReader(new Failing(), 1000, 1000).TryRead(out _),
        };

        var messages = new List<string>();
        foreach (var run in cases)
        {
            var thrown = Record.Exception(run);

            thrown.Should().BeOfType<TenantImportPartException>();
            thrown!.InnerException.Should().BeNull("an inner exception carries the text of the failure");
            messages.Add(thrown.Message);
        }

        messages.Should().HaveCount(4);
        messages.Should().OnlyContain(m => !m.Contains(Marker, StringComparison.Ordinal));
        messages.Should().BeSubsetOf([
            TenantImportPartException.TooLarge, TenantImportPartException.LineTooLong,
            TenantImportPartException.TooFewRows, TenantImportPartException.NotReadable]);
    }
}
