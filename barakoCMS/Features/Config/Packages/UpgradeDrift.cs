namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// Which keys a plan of one file against the tenant would change. Used twice: for the installed file,
/// where a change is a document the tenant edited or removed, and for the new file, where no change
/// means the tenant already holds the document as the file has it.
/// </summary>
/// <param name="Changed">Per section, the canonical keys the plan would change.</param>
/// <param name="Untrusted">Sections the plan could not be read for, so every key counts as changed.</param>
internal sealed record UpgradeDrift(
    IReadOnlyDictionary<string, IReadOnlySet<string>> Changed, IReadOnlySet<string> Untrusted)
{
    public static UpgradeDrift None { get; } = new(new Dictionary<string, IReadOnlySet<string>>(), new HashSet<string>());

    public bool IsChanged(string section, string key) =>
        Untrusted.Contains(section)
        || !Changed.TryGetValue(section, out var keys)
        || keys.Contains(UpgradeKeys.Canonical(section, key));

    /// <summary>Whether the plan was read for this section. When it was not, nothing is said from it.</summary>
    public bool Knows(string section) => !Untrusted.Contains(section) && Changed.ContainsKey(section);

    /// <summary>
    /// Turns a plan into the keys it changes. A section that was asked about and is not in the plan,
    /// a plan that did not answer 200, and a section with an error, a conflict or a refusal are all
    /// untrusted: every key of them counts as changed, which asks for a decision and overwrites
    /// nothing. The engine leaves later sections out of a plan that answers 200 when a write takes a
    /// name while it stages (its unique violation stop), so a missing section is not an empty one.
    /// </summary>
    /// <param name="sections">The sections the plan was asked for.</param>
    /// <param name="status">The status the plan answered.</param>
    /// <param name="plan">The plan.</param>
    /// <param name="against">The file the plan is of, as a note names it.</param>
    /// <param name="effect">What a section that cannot be read means for its items, as a note says it.</param>
    public static UpgradeRead Read(
        IReadOnlyCollection<string> sections, int status, ConfigPlanResponse plan, string against,
        string effect = "every document there is treated as changed here")
    {
        var notes = new List<string>();
        var changed = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var untrusted = new HashSet<string>(StringComparer.Ordinal);

        if (status != 200)
        {
            untrusted.UnionWith(sections);
            notes.Add($"The {against} could not be planned against this tenant ({string.Join(", ", sections.Order(StringComparer.Ordinal))}), so {effect}.");
            return new UpgradeRead(new UpgradeDrift(changed, untrusted), ChangeIndex.Empty, notes);
        }

        var trusted = new List<ConfigSectionPlanResponse>();
        foreach (var section in sections.Order(StringComparer.Ordinal))
        {
            var planned = plan.Sections.FirstOrDefault(s => s.Section == section);
            var problem = planned is null
                ? "the plan did not return it"
                : planned.Errors.Concat(planned.Conflicts).Concat(planned.Refusals).FirstOrDefault();
            if (problem is not null)
            {
                untrusted.Add(section);
                notes.Add($"'{section}' could not be compared with the {against} ({problem}), so {effect}.");
                continue;
            }

            trusted.Add(planned!);
            changed[section] = planned!.Changes.Select(c => UpgradeKeys.Canonical(section, c.Key)).ToHashSet(StringComparer.Ordinal);
        }

        return new UpgradeRead(new UpgradeDrift(changed, untrusted), new ChangeIndex(trusted), notes);
    }
}

/// <summary>A plan read for the keys it changes, the changes themselves, and what to tell the reviewer.</summary>
internal sealed record UpgradeRead(UpgradeDrift View, ChangeIndex Changes, List<string> Notes);
