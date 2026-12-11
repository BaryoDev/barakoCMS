using System.Text.Json;

namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// How a key a file writes and a key the tenant's export writes are the same document. The engine
/// stores a content type name, a numbering key and the type half of a rule key in a normal form, so a
/// file that says <c>BlogPost</c> is held as <c>blogpost</c>. The rules here are the providers' own:
/// <c>ContentTypeName.Normalize</c> for a content type, the numbering provider's own lower case for
/// numbering, and for a rule the role exactly and the type normalised. Every other section matches its keys exactly.
/// </summary>
internal static class UpgradeKeys
{
    /// <summary>The key two spellings of one document share.</summary>
    public static string Canonical(string section, string key) => section switch
    {
        "contentTypes" => barakoCMS.Core.ContentTypeName.Normalize(key),
        "numbering" => barakoCMS.Features.Numbering.NumberingConfigProvider.Lowered(key),
        "permissionRules" => CanonicalRule(key),
        _ => key,
    };

    /// <summary>
    /// The tenant's documents of a section, each held under the key a file names it by when a file
    /// names it, and under its own key when neither does. A document keyed here is found by the
    /// classifier, and one that is not stays the tenant's own.
    /// </summary>
    public static IReadOnlyDictionary<string, JsonElement> Align(
        string section, IEnumerable<string> fileKeys, IReadOnlyDictionary<string, JsonElement> held)
    {
        var named = fileKeys.Distinct(StringComparer.Ordinal)
            .GroupBy(k => Canonical(section, k), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var aligned = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (heldKey, document) in held)
        {
            if (named.TryGetValue(Canonical(section, heldKey), out var names))
            {
                foreach (var name in names)
                {
                    aligned[name] = document;
                }
            }
            else
            {
                aligned[heldKey] = document;
            }
        }

        return aligned;
    }

    /// <summary>
    /// The installed file's documents of a section, each under the key the new file gives the same
    /// document when the two files spell it differently. The provider stores <c>Editor/BlogPost</c> and
    /// <c>Editor/blogpost</c> as one rule, so they are one key here, not a drop and an add. In a section
    /// that matches keys exactly, <c>Digest</c> and <c>digest</c> are two documents and stay two keys.
    /// </summary>
    public static IReadOnlyDictionary<string, JsonElement> Respell(
        string section, IReadOnlyDictionary<string, JsonElement> installed, IEnumerable<string> incomingKeys)
    {
        var spelled = incomingKeys.GroupBy(k => Canonical(section, k), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Order(StringComparer.Ordinal).First(), StringComparer.Ordinal);
        var respelled = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, document) in installed.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            // A file that already spells the key as the new file does keeps its other spellings as they are.
            var name = spelled.TryGetValue(Canonical(section, key), out var incoming) && !installed.ContainsKey(incoming) ? incoming : key;
            if (!respelled.TryAdd(name, document))
            {
                respelled[key] = document;
            }
        }

        return respelled;
    }

    private static string CanonicalRule(string key)
    {
        var at = key.LastIndexOf('/');
        return at <= 0 ? key : key[..at] + "/" + barakoCMS.Core.ContentTypeName.Normalize(key[(at + 1)..]);
    }
}

/// <summary>The changes of a plan found by section and key, under <see cref="UpgradeKeys.Canonical"/>.</summary>
internal sealed class ChangeIndex
{
    private readonly Dictionary<(string Section, string Key), ConfigChangeResponse> byKey = [];

    public ChangeIndex(IEnumerable<ConfigSectionPlanResponse> sections)
    {
        foreach (var section in sections)
        {
            foreach (var change in section.Changes)
            {
                byKey.TryAdd((section.Section, UpgradeKeys.Canonical(section.Section, change.Key)), change);
            }
        }
    }

    public static ChangeIndex Empty { get; } = new([]);

    public ConfigChangeResponse? Find(string section, string key) =>
        byKey.GetValueOrDefault((section, UpgradeKeys.Canonical(section, key)));
}
