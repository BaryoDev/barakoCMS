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

    private const int MaxTagBytes = 1024 * 1024;

    private static readonly uint[] ChecksumTable = BuildChecksumTable();
    private static readonly DateTimeOffset FixedTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly WorkbookLimits _limits;
    private readonly List<string> _order = [];
    private readonly Dictionary<string, (byte[] Content, DateTimeOffset Modified)> _parts = new(StringComparer.OrdinalIgnoreCase);

    private int _xmlNodes;

    public WorkbookPackage()
        : this(WorkbookLimits.Default)
    {
    }

    private WorkbookPackage(WorkbookLimits limits) => _limits = limits;

    public static WorkbookPackage Open(byte[] file, WorkbookLimits limits)
    {
        if (file.Length > limits.MaxFileBytes)
        {
            throw new WorkbookException("The file is larger than the limit.");
        }

        WorkbookPackage package = new(limits);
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

    public IReadOnlyList<string> Names => _order;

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

        CheckTagLength(part.Content);
        XmlReaderSettings settings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        try
        {
            using (XmlReader counter = XmlReader.Create(new MemoryStream(part.Content, writable: false), settings))
            {
                CountNodes(counter);
            }

            using XmlReader reader = XmlReader.Create(new MemoryStream(part.Content, writable: false), settings);
            return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException error)
        {
            throw new WorkbookException($"The part '{name}' is not XML this will read.", error);
        }
    }

    /// <summary>
    /// The XML reader holds one whole tag at a time, so a tag of millions of attributes would cost a gigabyte
    /// before the nodes could be counted. Neither an attribute nor the text of a cell can hold a bare opening
    /// bracket, so the distance between two of them bounds both.
    /// </summary>
    private static void CheckTagLength(byte[] content)
    {
        if (content.AsSpan().IndexOf((byte)0) >= 0)
        {
            throw new WorkbookException("The file has a part that is not written in UTF-8.");
        }

        ReadOnlySpan<byte> rest = content;
        while (!rest.IsEmpty)
        {
            int next = rest[1..].IndexOf((byte)'<') + 1;
            if ((next == 0 ? rest.Length : next) > MaxTagBytes)
            {
                throw new WorkbookException("The file has a part with one element that is far too long.");
            }

            rest = next == 0 ? [] : rest[next..];
        }
    }

    /// <summary>Runs before anything is built in memory, and counts over every part read so far.</summary>
    private void CountNodes(XmlReader reader)
    {
        int merges = 0;
        int namespaces = 0;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.EndElement)
            {
                continue;
            }

            _xmlNodes += 1 + reader.AttributeCount;
            if (_xmlNodes > _limits.MaxXmlNodes)
            {
                throw new WorkbookException("The workbook has more cells and other elements than the limit.");
            }

            if (reader.Depth >= _limits.MaxDepth)
            {
                throw new WorkbookException("The file has a part with elements nested deeper than the limit.");
            }

            merges += reader.LocalName == "mergeCell" ? 1 : 0;
            namespaces += Declarations(reader);
            if (reader.AttributeCount > _limits.MaxAttributes || namespaces > _limits.MaxNamespaces || merges > _limits.MaxMerges)
            {
                throw new WorkbookException("The file has more attributes, namespaces or merged ranges than the limit.");
            }
        }
    }

    private static int Declarations(XmlReader reader)
    {
        int found = 0;
        while (reader.MoveToNextAttribute())
        {
            found += reader.Prefix == "xmlns" || reader.Name == "xmlns" ? 1 : 0;
        }

        reader.MoveToElement();
        return found;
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
