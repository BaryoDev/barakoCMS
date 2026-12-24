using barakoCMS.Models;

namespace PhSchool.Module.Mapping;

/// <summary>A stored entry left out of an answer because it cannot be read. The message names the field and never the value.</summary>
internal sealed record NotReadable(Guid Id, string Type, string Message);

/// <summary>Reads entries one by one for a page about one person, where one bad entry must not hide the others.</summary>
/// <remarks>Never for a sum or a balance: without the entry left out it would be wrong and look right.</remarks>
internal static class ReadableEntries
{
    public static IReadOnlyList<T> Read<T>(IEnumerable<Content> entries, Func<Content, T> read, ICollection<NotReadable> left)
    {
        var done = new List<T>();
        foreach (var entry in entries)
        {
            try
            {
                done.Add(read(entry));
            }
            catch (UnreadableRecordException e)
            {
                left.Add(new NotReadable(entry.Id, entry.ContentType, e.Message));
            }
        }

        return done;
    }

    /// <summary>One field of an entry that is shown without it.</summary>
    public static T? Field<T>(Content entry, Func<EntryReader, T?> read, ICollection<NotReadable> left)
    {
        try
        {
            return read(new EntryReader(entry, entry.ContentType));
        }
        catch (UnreadableRecordException e)
        {
            left.Add(new NotReadable(entry.Id, entry.ContentType, e.Message));
            return default;
        }
    }
}
