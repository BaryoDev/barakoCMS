using FluentAssertions;
using PhSchool.Rules.Model;
using Xunit;

namespace PhSchool.Rules.Tests.Model;

public class NamesakesTests
{
    private static readonly DateOnly May = new(2014, 5, 6);
    private static readonly DateOnly June = new(2014, 6, 7);

    private static IReadOnlyDictionary<string, string> Labels(params Namesakes.Shown[] learners) => Namesakes.TellApart(learners, id => "record " + id);

    [Fact]
    public void Learners_with_names_of_their_own_get_nothing_more() =>
        Labels(new("a", "Bakya, Andoy", May, "999900000001"), new("b", "Bakya, Andoy T.", May, "999900000002")).Should()
            .BeEquivalentTo(new Dictionary<string, string> { ["a"] = "Bakya, Andoy", ["b"] = "Bakya, Andoy T." });

    [Fact]
    public void Two_with_one_name_are_told_apart_by_their_birth_dates_and_nobody_else_is_changed() =>
        Labels(new("a", "Bakya, Andoy", May, "999900000001"), new("b", "BAKYA, Andoy", June, "999900000002"), new("c", "Salakot, Inday", May, null)).Should()
            .BeEquivalentTo(new Dictionary<string, string> { ["a"] = "Bakya, Andoy, born 2014-05-06", ["b"] = "BAKYA, Andoy, born 2014-06-07", ["c"] = "Salakot, Inday" });

    [Fact]
    public void The_same_birth_date_or_none_gives_the_LRN() =>
        Labels(new("a", "Bakya, Andoy", May, "999900000001"), new("b", "Bakya, Andoy", May, "999900000002"), new("c", "Bakya, Andoy", null, "999900000003"), new("d", "Bakya, Andoy", June, "999900000004")).Should()
            .BeEquivalentTo(new Dictionary<string, string>
            {
                ["a"] = "Bakya, Andoy, LRN 999900000001", ["b"] = "Bakya, Andoy, LRN 999900000002", ["c"] = "Bakya, Andoy, LRN 999900000003", ["d"] = "Bakya, Andoy, born 2014-06-07",
            });

    [Fact]
    public void When_date_and_LRN_are_the_same_or_hidden_the_record_is_named() =>
        Labels(new("a", "Bakya, Andoy", May, "999900000001"), new("b", "Bakya, Andoy", May, "999900000001"), new("c", "Bakya, Andoy", null, null)).Should()
            .BeEquivalentTo(new Dictionary<string, string> { ["a"] = "Bakya, Andoy, record a", ["b"] = "Bakya, Andoy, record b", ["c"] = "Bakya, Andoy, record c" });
}
