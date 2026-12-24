using System.IO.Compression;
using System.Text;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>Opens and builds workbook files without the code under test.</summary>
internal static class WorkbookFiles
{
    public static Dictionary<string, byte[]> Parts(byte[] file)
    {
        using ZipArchive zip = new(new MemoryStream(file), ZipArchiveMode.Read);
        Dictionary<string, byte[]> parts = [];
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            using MemoryStream content = new();
            using Stream source = entry.Open();
            source.CopyTo(content);
            parts.Add(entry.FullName, content.ToArray());
        }

        return parts;
    }

    public static string PartText(byte[] file, string part) => Encoding.UTF8.GetString(Parts(file)[part]);

    public static byte[] Zip(IEnumerable<KeyValuePair<string, byte[]>> parts)
    {
        using MemoryStream stream = new();
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] content) in parts)
            {
                using Stream target = zip.CreateEntry(name).Open();
                target.Write(content);
            }
        }

        return stream.ToArray();
    }
}
