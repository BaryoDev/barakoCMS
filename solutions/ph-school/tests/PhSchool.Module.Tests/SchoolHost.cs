using BarakoCMS.Testing;
using PhSchool.Module.ContentTypes;
using Xunit;

namespace PhSchool.Module.Tests;

/// <summary>One host for every test. Each school is a tenant of its own, so tests share nothing.</summary>
public sealed class SchoolHost() : BarakoTestHost(options =>
{
    options.Modules.Add(new PhSchoolModule());
    options.Modules.Add(new MadeUpBlanksModule());

    // Every client of a test host shares one address, so the suite would wait in the limiter's queue.
    foreach (var window in new[] { "Global", "Batch" })
    {
        options.Settings[$"RateLimiting:{window}:PermitLimit"] = "100000";
    }

    options.Settings["Tenants:Export:Directory"] = Path.Combine(Path.GetTempPath(), $"phschool-exports-{Guid.NewGuid():N}");

    // Core refuses a transition by whoever created the entry. A school with one registrar has to
    // turn this on, and these tests are such a school.
    foreach (var move in EnrolmentMoves.All.Select(m => m.Name).Append(EnrolmentMoves.UndoCompletion))
    {
        options.Settings[$"Lifecycle:AllowSelfTransition:{SchoolTypes.Enrolment}:{move}"] = "true";
    }
});

[CollectionDefinition(nameof(SchoolCollection))]
public sealed class SchoolCollection : ICollectionFixture<SchoolHost>;
