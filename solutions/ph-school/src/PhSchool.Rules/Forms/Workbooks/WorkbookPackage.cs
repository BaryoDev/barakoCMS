using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace PhSchool.Rules.Forms.Workbooks;

/// <summary>The parts of a workbook file, unpacked into memory. It opens the file as something a stranger sent.</summary>
internal sealed class WorkbookPackage
{
    // Below this size a high ratio is ordinary, for example a small part of repeated empty cells.
    private const int RatioFloorBytes = 256 * 1024;

    private static readonly uint[] ChecksumTable = BuildChecksumTable();
    private static readonly DateTimeOffset FixedTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly List<string> _order = [];
    private readonly Dictionary<string, (byte[] Content, DateTimeOffset Modified)> _parts = new(StringComparer.OrdinalIgnoreCase);

    public static WorkbookPackage Open(byte[] file, WorkbookLimits limits)
    {
        if (file.Length > limits.MaxFileBytes)
        {
            throw new WorkbookException("The file is larger than the limit.");
        }

        WorkbookPackage package = new();
        try
        {
            using ZipArchive zip = new(new MemoryStream(file, writable: false), ZipArchiveMode.Read);
            if (zip.Entries.Count > limits.MaxEntries)
            {
                throw new WorkbookException("The file has more parts than the limit.");
            }

            long total = 0;
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                CheckName(entry.FullName);
                byte[] content = Unpack(entry, limits, limits.MaxTotalBytes - total);
                total += content.Length;
                package.Add(entry.FullName, content, entry.LastWriteTime);
            }
        }
        catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException or ArgumentException)
        {
            throw new WorkbookException("The file is not a workbook this can read.", error);
        }

        return package;
    }

    public void Add(string name, byte[] content, DateTimeOffset? modified = null)
    {
        if (!_parts.TryAdd(name, (content, modified ?? FixedTime)))
        {
            throw new WorkbookException("The file has two parts with one name.");
        }

        _order.Add(name);
    }

    public bool Has(string name) => _parts.ContainsKey(name);

    public void Remove(string name)
    {
        _parts.Remove(name);
        _order.RemoveAll(part => string.Equals(part, name, StringComparison.OrdinalIgnoreCase));
    }

    public XDocument ReadXml(string name)
    {
        if (!_parts.TryGetValue(name, out (byte[] Content, DateTimeOffset Modified) part))
        {
            throw new WorkbookException($"The workbook has no part '{name}'.");
        }

        XmlReaderSettings settings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        try
        {
            using XmlReader reader = XmlReader.Create(new MemoryStream(part.Content, writable: false), settings);
            return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException error)
        {
            throw new WorkbookException($"The part '{name}' is not XML this will read.", error);
        }
    }

    public void ReplaceXml(string name, XDocument document)
    {
        using MemoryStream stream = new();
        XmlWriterSettings settings = new() { Encoding = new UTF8Encoding(false), NewLineHandling = NewLineHandling.Entitize };
        using (XmlWriter writer = XmlWriter.Create(stream, settings))
        {
            document.Save(writer);
        }

        _parts[name] = (stream.ToArray(), _parts[name].Modified);
    }

    public byte[] ToBytes()
    {
        using MemoryStream stream = new();
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (string name in _order)
            {
                (byte[] content, DateTimeOffset modified) = _parts[name];
                ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.LastWriteTime = modified;
                entry.ExternalAttributes = 0;
                using Stream target = entry.Open();
                target.Write(content);
            }
        }

        return stream.ToArray();
    }

    private static void CheckName(string name)
    {
        bool safe = name.Length > 0
            && name[0] != '/'
            && name.AsSpan().IndexOfAny('\\', ':', '\0') < 0
            && !name.Split('/').Any(step => step is "." or "..");
        if (!safe)
        {
            throw new WorkbookException("The file has a part whose name leads outside the workbook.");
        }
    }

    /// <summary>Counts what really comes out, because the sizes written in the file are whatever its author wrote.</summary>
    private static byte[] Unpack(ZipArchiveEntry entry, WorkbookLimits limits, long left)
    {
        long byRatio = Math.Max(RatioFloorBytes, entry.CompressedLength * limits.MaxCompressionRatio);
        long most = Math.Min(Math.Min(limits.MaxEntryBytes, left), byRatio);
        if (entry.Length > most)
        {
            throw new WorkbookException("The file unpacks to more than the limit.");
        }

        using Stream source = entry.Open();
        using MemoryStream target = new();
        byte[] buffer = new byte[81_920];
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            if (target.Length + read > most)
            {
                throw new WorkbookException("The file unpacks to more than the limit.");
            }

            target.Write(buffer, 0, read);
        }

        byte[] content = target.ToArray();
        return content.Length == entry.Length && Checksum(content) == entry.Crc32
            ? content
            : throw new WorkbookException("The file has a part that is damaged.");
    }

    /// <summary>CRC-32. The base library stops at the length a part claims and does not check this itself.</summary>
    private static uint Checksum(byte[] content)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in content)
        {
            crc = ChecksumTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] BuildChecksumTable()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint entry = i;
            for (int bit = 0; bit < 8; bit++)
            {
                entry = (entry & 1) == 1 ? (entry >> 1) ^ 0xEDB88320 : entry >> 1;
            }

            table[i] = entry;
        }

        return table;
    }
}
