using barakoCMS.Events;
using barakoCMS.Infrastructure.Services;
using FluentAssertions;
using JasperFx.Events;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// Issue #228: an event says when the change happened, so a rebuild reproduces the timestamps.
/// </summary>
/// <remarks>
/// Two clocks answered that question and they were not the same. The writer stamped
/// <c>DateTime.UtcNow</c> as it applied the event to the document; Marten stamped the transaction
/// time when the event committed, and a replay could only see the second, so a rebuilt document
/// differed from the original by the write latency.
///
/// The half that needs testing hardest is not the new behaviour, it is the old data: an event
/// written before 4.0 has no <c>OccurredAt</c> and deserialises to <c>default</c>. Treating that as
/// an answer would rebuild those documents at year one.
/// </remarks>
[Collection("Integration1")]
public class ContentEventOccurredAtTests
{
    private readonly IntegrationTestFixture _fixture;

    public ContentEventOccurredAtTests(IntegrationTestFixture fixture) => _fixture = fixture;

    /// <summary>An event that states its time is replayed at that time, not at the commit time.</summary>
    [Fact]
    public async Task A_stamped_event_is_replayed_at_the_time_it_states()
    {
        var occurred = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var id = await StreamAsync(new ContentCreated(
            Guid.NewGuid(), "article", new Dictionary<string, object> { ["Title"] = "stamped" },
            barakoCMS.Models.ContentStatus.Published, Guid.NewGuid(), "stamped",
            barakoCMS.Models.SensitivityLevel.Public, occurred));

        var rebuilt = await FoldAsync(id);

        rebuilt.CreatedAt.Should().Be(occurred,
            "the event carries the time the change happened, and a rebuild reads it");
        rebuilt.UpdatedAt.Should().Be(occurred);
    }

    /// <summary>
    /// An event written before 4.0 falls back to the commit time rather than to year one.
    /// </summary>
    /// <remarks>
    /// The stamp is left at <c>default</c>, which is what deserialising pre-4.0 JSON produces: the
    /// field is absent, so the property takes its default. A stamp read from the clock is not the
    /// right stand-in, because it never exercises the fallback at all. The stored row itself is read
    /// back by the two tests below that write the JSON an older version stored.
    ///
    /// The assertion is deliberately not "equals the Marten timestamp exactly" but "is a plausible
    /// recent time", because the point is that it is neither <c>default</c> nor invented.
    /// </remarks>
    [Fact]
    public async Task An_event_with_no_stamp_falls_back_to_the_commit_time()
    {
        var id = await StreamAsync(Unstamped());

        var rebuilt = await FoldAsync(id);

        rebuilt.CreatedAt.Should().NotBe(default,
            "an unstamped event must not rebuild the document at year one");
        rebuilt.CreatedAt.Should().BeAfter(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        rebuilt.CreatedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(5),
            "the fallback is the commit time, which for an event just written is about now");
    }

    /// <summary>
    /// A stream written before 4.0, whose events have no stamp, rebuilds at the times the store
    /// recorded.
    /// </summary>
    /// <remarks>
    /// The rows hold the JSON a 3.x writer stored, field for field, in the two shapes 3.x wrote: the
    /// three event classes with no <c>SearchText</c> (3.20.1 and earlier), and with it on the first
    /// two (3.21.0). Neither had <c>Sensitivity</c> or <c>OccurredAt</c>. The row times are set to a
    /// year long past, so a rebuild that read the clock, or left the stamp at <c>default</c>, shows.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stream_written_before_4_0_rebuilds_at_the_times_the_store_recorded(bool withSearchText)
    {
        var id = Guid.NewGuid();
        var author = Guid.NewGuid();
        var editor = Guid.NewGuid();
        var archiver = Guid.NewGuid();
        var recorded = new[]
        {
            new DateTime(2019, 5, 6, 7, 8, 9, DateTimeKind.Utc),
            new DateTime(2019, 6, 7, 8, 9, 10, DateTimeKind.Utc),
            new DateTime(2019, 7, 8, 9, 10, 11, DateTimeKind.Utc),
        };
        var createdText = withSearchText ? ",\"SearchText\":\"first\"" : "";
        var updatedText = withSearchText ? ",\"SearchText\":\"second\"" : "";

        await StoreRowsAsync(id, recorded,
            (new ContentCreated(id, "article", new(), default, default, null, default, DateTime.UtcNow),
                $$"""{"Id":"{{id}}","ContentType":"article","Data":{"Title":"first"},"Status":1,"CreatedBy":"{{author}}"{{createdText}} }"""),
            (new ContentUpdated(id, new(), default, null, DateTime.UtcNow),
                $$"""{"Id":"{{id}}","Data":{"Title":"second"},"UpdatedBy":"{{editor}}"{{updatedText}} }"""),
            (new ContentStatusChanged(id, default, default, DateTime.UtcNow),
                $$"""{"Id":"{{id}}","NewStatus":2,"UpdatedBy":"{{archiver}}"}"""));

        var stream = await ReadStreamAsync(id);

        stream.Should().HaveCount(3);
        stream.Select(e => e.Data).Should().AllSatisfy(
            e => ((IContentEvent)e).OccurredAt.Should().Be(default(DateTime),
                "a row from before 4.0 has no stamp, and the event reads as default"));
        var created = stream[0].Data.Should().BeOfType<ContentCreated>().Subject;
        created.Id.Should().Be(id);
        created.ContentType.Should().Be("article");
        created.Status.Should().Be(barakoCMS.Models.ContentStatus.Published);
        created.CreatedBy.Should().Be(author);
        created.SearchText.Should().Be(withSearchText ? "first" : null);
        created.Sensitivity.Should().Be(barakoCMS.Models.SensitivityLevel.Public);
        stream[1].Data.Should().BeOfType<ContentUpdated>().Which.UpdatedBy.Should().Be(editor);
        stream[2].Data.Should().BeOfType<ContentStatusChanged>().Which.NewStatus
            .Should().Be(barakoCMS.Models.ContentStatus.Archived);
        stream.Select(e => e.Timestamp.UtcDateTime).Should().Equal(recorded,
            "the rows were given those times, and the events read them");

        var rebuilt = ContentProjection.Fold(stream)!;

        rebuilt.CreatedAt.Should().Be(recorded[0]);
        rebuilt.UpdatedAt.Should().Be(recorded[2]);
        rebuilt.Status.Should().Be(barakoCMS.Models.ContentStatus.Archived);
        rebuilt.Sensitivity.Should().Be(barakoCMS.Models.SensitivityLevel.Public);
        rebuilt.CreatedBy.Should().Be(author);
        rebuilt.LastModifiedBy.Should().Be(archiver);
        rebuilt.Data.Should().ContainKey("Title").WhoseValue.Should().Be("second");
        rebuilt.SearchText.Should().Be(withSearchText ? "second" : null);
    }

    /// <summary>
    /// A stream written by 4.0 to 5.x, one row of each event type that had a constructor without a
    /// stamp, rebuilds at the stamps the events carry and not at the row times or the clock.
    /// </summary>
    /// <remarks>
    /// Each row holds the JSON those versions stored for the type, every field and no other. The
    /// row times are set to a year before every stamp, so the answer cannot come from the store.
    /// Were a stamp read from the clock, or took the value of a constructor that fills it in, the
    /// events below would read the time of the test and not the time written in the row.
    /// </remarks>
    [Fact]
    public async Task A_stream_written_by_4_0_to_5_x_rebuilds_at_the_stamps_it_stored()
    {
        var id = Guid.NewGuid();
        var author = Guid.NewGuid();
        var editor = Guid.NewGuid();
        var scheduler = Guid.NewGuid();
        var classifier = Guid.NewGuid();
        var mover = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var stamps = Enumerable.Range(0, 7)
            .Select(i => new DateTime(2021, 3, 4 + i, 5, 6, 7, DateTimeKind.Utc).AddTicks(1234567 + i))
            .ToArray();
        var recorded = Enumerable.Repeat(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), 7).ToArray();
        string At(int i) => stamps[i].ToString("O");

        await StoreRowsAsync(id, recorded,
            (new ContentCreated(id, "article", new(), default, default, null, default, DateTime.UtcNow),
                $$"""{"Id":"{{id}}","ContentType":"article","Data":{"Title":"first"},"Status":1,"CreatedBy":"{{author}}","SearchText":"first","Sensitivity":1,"OccurredAt":"{{At(0)}}"}"""),
            (new ContentUpdated(id, new(), default, null, DateTime.UtcNow),
                $$"""{"Id":"{{id}}","Data":{"Title":"second"},"UpdatedBy":"{{editor}}","SearchText":"second","OccurredAt":"{{At(1)}}"}"""),
            (new ContentStatusChanged(id, default, default, DateTime.UtcNow),
                $$"""{"Id":"{{id}}","NewStatus":3,"UpdatedBy":"{{scheduler}}","OccurredAt":"{{At(2)}}"}"""),
            (new ContentScheduled(id, null, null, default, DateTime.UtcNow),
                $$"""{"Id":"{{id}}","ScheduledPublishAt":"2031-01-01T00:00:00Z","ScheduledUnpublishAt":null,"UpdatedBy":"{{scheduler}}","OccurredAt":"{{At(3)}}"}"""),
            (new ContentSensitivityChanged(id, default, default, DateTime.UtcNow),
                $$"""{"Id":"{{id}}","Sensitivity":2,"UpdatedBy":"{{classifier}}","OccurredAt":"{{At(4)}}"}"""),
            (new ContentTransitioned(id, "x", "x", "x", default, DateTime.UtcNow),
                $$"""{"Id":"{{id}}","Transition":"submit","FromState":"draft","ToState":"review","UpdatedBy":"{{mover}}","OccurredAt":"{{At(5)}}"}"""),
            (new ContentFieldSensitivityChanged(id, "x", default, default, null, default, DateTime.UtcNow),
                $$"""{"Id":"{{id}}","Field":"Salary","From":0,"To":2,"SearchText":"scrubbed","ChangedBy":"{{admin}}","OccurredAt":"{{At(6)}}"}"""));

        var stream = await ReadStreamAsync(id);

        stream.Should().HaveCount(7);
        stream.Select(e => e.Data.GetType()).Should().Equal(
            typeof(ContentCreated), typeof(ContentUpdated), typeof(ContentStatusChanged),
            typeof(ContentScheduled), typeof(ContentSensitivityChanged), typeof(ContentTransitioned),
            typeof(ContentFieldSensitivityChanged));
        stream.Select(e => ((IContentEvent)e.Data).OccurredAt).Should().Equal(stamps,
            "every event reads the stamp stored in its row, to the tick");

        var rebuilt = ContentProjection.Fold(stream)!;

        rebuilt.CreatedAt.Should().Be(stamps[0]);
        rebuilt.UpdatedAt.Should().Be(stamps[5], "the field sensitivity change leaves UpdatedAt alone");
        rebuilt.Status.Should().Be(barakoCMS.Models.ContentStatus.Scheduled);
        rebuilt.Sensitivity.Should().Be(barakoCMS.Models.SensitivityLevel.Hidden);
        rebuilt.ScheduledPublishAt.Should().Be(new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        rebuilt.ScheduledUnpublishAt.Should().BeNull();
        rebuilt.LifecycleState.Should().Be("review");
        rebuilt.CreatedBy.Should().Be(author);
        rebuilt.LastModifiedBy.Should().Be(mover);
        rebuilt.SearchText.Should().Be("scrubbed");
        rebuilt.Data.Should().ContainKey("Title").WhoseValue.Should().Be("second");
    }

    /// <summary>Every content event answers the question, so the projection never has to special-case one.</summary>
    [Fact]
    public void Every_content_event_carries_the_time_it_happened()
    {
        var events = typeof(ContentCreated).Assembly.GetTypes()
            .Where(t => t.Namespace == "barakoCMS.Events"
                     && t.IsClass && !t.IsAbstract
                     && t.Name.StartsWith("Content", StringComparison.Ordinal))
            .ToList();

        events.Should().NotBeEmpty("the events live in that namespace, or this stopped looking");
        events.Should().OnlyContain(t => typeof(IContentEvent).IsAssignableFrom(t),
            "a content event that does not say when it happened cannot be replayed at that time, and "
          + "the projection would fall back to the commit time without anything looking wrong");
    }

    private static ContentCreated Unstamped() => new(
        Guid.NewGuid(), "article", new Dictionary<string, object> { ["Title"] = "old" },
        barakoCMS.Models.ContentStatus.Published, Guid.NewGuid(), "old",
        barakoCMS.Models.SensitivityLevel.Public, default);

    /// <summary>
    /// Starts a stream with the given events, then replaces each row's JSON and time with what an
    /// older version stored.
    /// </summary>
    /// <remarks>
    /// Marten writes the row, so the stream, the type name and the tenant are the ones this store
    /// reads. Only the <c>data</c> and <c>timestamp</c> columns change, and a read goes back through
    /// Marten's own serializer, so what is under test is how it rebuilds the stored text.
    /// </remarks>
    private async Task StoreRowsAsync(
        Guid id, DateTime[] recorded, params (object Event, string Json)[] rows)
    {
        var ct = TestContext.Current.CancellationToken;
        using (var scope = _fixture.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Events.StartStream<barakoCMS.Models.Content>(id, rows.Select(r => r.Event).ToArray());
            await session.SaveChangesAsync(ct);
        }

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(ct);
        for (var i = 0; i < rows.Length; i++)
        {
            await using var command = new NpgsqlCommand(
                "update public.mt_events set data = @data, \"timestamp\" = @recorded "
                + "where stream_id = @stream and version = @version", connection);
            command.Parameters.AddWithValue("data", NpgsqlDbType.Jsonb, rows[i].Json);
            command.Parameters.AddWithValue("recorded", NpgsqlDbType.TimestampTz, recorded[i]);
            command.Parameters.AddWithValue("stream", id);
            command.Parameters.AddWithValue("version", i + 1);
            (await command.ExecuteNonQueryAsync(ct)).Should().Be(1, "each event is one row of the stream");
        }
    }

    private async Task<IReadOnlyList<IEvent>> ReadStreamAsync(Guid id)
    {
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        return await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
    }

    private async Task<Guid> StreamAsync(ContentCreated created)
    {
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Events.StartStream<barakoCMS.Models.Content>(created.Id, created);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return created.Id;
    }

    private async Task<barakoCMS.Models.Content> FoldAsync(Guid id)
    {
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var stream = await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);

        var rebuilt = ContentProjection.Fold(stream);
        rebuilt.Should().NotBeNull("the stream was just written");
        return rebuilt!;
    }
}
