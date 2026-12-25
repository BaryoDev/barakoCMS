using System.Runtime.CompilerServices;
using FluentAssertions;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Grading.ReportCard;
using PhSchool.Rules.Model;
using Xunit;

namespace PhSchool.Rules.Tests.Grading;

public class GradingDocsTests
{
    internal static IEnumerable<Setting> EverySetting()
    {
        List<Setting> settings = [PolicyAdoption.Default, ReportCards.Layout, ReportCards.Issued, .. SeniorHighForms.Settings];
        for (int year = GradingPolicyTable.FirstYear; year <= GradingPolicyTable.LastYear; year++)
        {
            SchoolCalendarFacts facts = SchoolCalendars.For(new SchoolYear(year)).Value;
            settings.AddRange([facts.TermCount, facts.Terms, facts.EndOfTerm, facts.MostClassDays, facts.FewestClassDays, facts.Start]);
            for (int grade = 0; grade <= 12; grade++)
            {
                settings.AddRange(GradingPolicyTable.For(new SchoolYear(year), new GradeLevel(grade)).Value.Settings());
            }
        }

        return settings;
    }

    internal static string SolutionFolder([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", ".."));

    [Fact]
    public void The_rule_table_lists_every_setting_with_its_status_and_open_flag()
    {
        string[] lines = File.ReadAllLines(Path.Combine(SolutionFolder(), "docs", "grading.md"));
        List<string> documented = [.. lines
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries))
            .Where(cells => cells.Length == 7 && Enum.TryParse<RuleStatus>(cells[4], out _))
            .Select(cells => $"{cells[1]} {cells[4]} {(cells[5].StartsWith("OPEN", StringComparison.Ordinal) ? "OPEN" : cells[5])}")];
        List<string> inCode = [.. EverySetting()
            .Select(setting => $"{setting.Key} {setting.Source.Status} {(setting.IsOpen ? "OPEN" : "no")}").Distinct()];

        inCode.Should().HaveCountGreaterThan(60);
        documented.Should().BeEquivalentTo(inCode);
    }
}
