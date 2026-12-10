using System.Reflection;
using System.Text.RegularExpressions;
using BarakoCMS.AI;
using barakoCMS.Features.Tenants.TenantDocuments;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The statements the vector path sends are built from three checked values, and nothing a request
/// carries reaches their text (#621). No database is needed to prove it.
/// </summary>
public class VectorSqlTests
{
    private static VectorSql Sql(int dimensions = 768) => new("extensions", "public", dimensions);

    private static IEnumerable<string> Statements(VectorSql sql) =>
    [
        sql.CreateTable, sql.CreateTypeIndex, sql.SyncTenantPolicy,
        sql.BackfillBatch, sql.Upsert, sql.Search(false), sql.Search(true), sql.HoldsVectors, sql.DocumentsExist,
        sql.DocumentTenants, sql.IndexStatus, sql.DocumentStatus, VectorSql.ReadColumnLength, VectorSql.ReadExtension,
    ];

    [Theory]
    [InlineData("public", true)]
    [InlineData("extensions", true)]
    [InlineData("_ext2", true)]
    [InlineData("", false)]
    [InlineData("Public", false)]
    [InlineData("a b", false)]
    [InlineData("a;drop table x", false)]
    [InlineData("a\"b", false)]
    [InlineData("a.b", false)]
    [InlineData("1abc", false)]
    [InlineData("abc\n", false)]
    public void Only_a_plain_lower_case_identifier_goes_in_a_statement(string name, bool allowed)
    {
        VectorSql.IsIdentifier(name).Should().Be(allowed);

        var make = () => new VectorSql(name, "public", 768);
        if (allowed) make.Should().NotThrow();
        else make.Should().Throw<ArgumentException>();

        var makeContent = () => new VectorSql("extensions", name, 768);
        if (allowed) makeContent.Should().NotThrow();
        else makeContent.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(768, true)]
    [InlineData(2000, true)]
    [InlineData(2001, false)]
    public void The_dimension_is_one_to_two_thousand_and_nothing_else_is_built(int dimensions, bool allowed)
    {
        var make = () => Sql(dimensions);

        if (allowed) make.Should().NotThrow();
        else make.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void No_member_takes_text_so_no_request_value_can_reach_the_statement()
    {
        // The constructor is the one place text goes in, and it checks it. Everything else a request
        // could supply is a parameter of the statement, never a part of its text.
        var members = typeof(VectorSql)
            .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .OfType<MethodInfo>()
            .Where(m => !m.IsSpecialName && m.Name != nameof(VectorSql.IsIdentifier))
            .ToList();
        members.Should().NotBeEmpty();

        foreach (var method in members)
        {
            method.GetParameters().Select(p => p.ParameterType).Should().NotContain(typeof(string),
                $"{method.Name} would let a caller put text in a statement");
        }
    }

    [Fact]
    public void Every_statement_is_the_same_text_whatever_the_request()
    {
        var one = Statements(Sql()).ToList();
        var two = Statements(Sql()).ToList();

        two.Should().Equal(one, "the text depends on the two schemas and the dimension only");
        Statements(Sql(32)).Should().NotEqual(one, "the dimension is in the text, and in the table name");
    }

    [Fact]
    public void Search_ranks_one_tenant_in_one_statement_with_a_limit_and_leaves_every_value_to_a_parameter()
    {
        var sql = Sql().Search(false);

        sql.Should().Contain("e.tenant_id = ?", "the tenant is named in the statement");
        sql.Should().Contain("c.tenant_id = e.tenant_id", "the entry is joined in the same tenant");
        sql.Should().Contain("ORDER BY").And.Contain(", e.id LIMIT ?", "entries at the same distance come back in id order");
        sql.Should().Contain("OPERATOR(extensions.<=>)", "the operator is schema qualified because the search path does not hold that schema");
        sql.Should().Contain("extensions.vector");
        sql.Should().Contain("c.data ->> 'ContentType' = e.content_type", "a retyped entry does not keep an old vector");
        sql.Should().Contain("'Status'").And.Contain("'Sensitivity'", "the entry has to be Published and Public now");
        Regex.Matches(sql, @"\?").Should().HaveCount(10);
        Sql().Search(true).Should().Contain("e.id = ANY(CAST(? AS uuid[]))");
        Regex.Matches(Sql().Search(true), @"\?").Should().HaveCount(11);
    }

    [Fact]
    public void Every_statement_that_reads_or_writes_rows_names_its_tenant()
    {
        var sql = Sql();

        sql.Upsert.Should().Contain("tenant_id").And.Contain("ON CONFLICT (tenant_id, id)");
        sql.Search(false).Should().Contain("e.tenant_id = ?");
        sql.HoldsVectors.Should().Contain("tenant_id = ?");
        Regex.Matches(sql.HoldsVectors, @"tenant_id = \?").Should().HaveCount(2);
        sql.IndexStatus.Should().Contain("e.tenant_id = ?").And.Contain("c.tenant_id = e.tenant_id", "the entry is joined in the same tenant");
        sql.DocumentStatus.Should().Contain("d.tenant_id = ?").And.Contain("c.tenant_id = d.tenant_id");
        Regex.Matches(sql.IndexStatus, @"\?").Should().HaveCount(4);
        Regex.Matches(sql.DocumentStatus, @"\?").Should().HaveCount(4);
        sql.BackfillBatch.Should().Contain("e.tenant_id = ?");
        sql.BackfillBatch.Should().Contain("INSERT INTO public.barako_ai_embedding_vectors_768 (tenant_id");
    }

    [Fact]
    public void The_table_is_named_for_its_dimension_and_core_counts_and_erases_tables_of_that_name()
    {
        VectorSql.TablePrefix.Should().Be(CoreTenantDocuments.AiVectorTablePrefix,
            "a tenant's count and erase list the tables by this text, so a change to one has to change both");
        Sql(768).TableName.Should().Be("barako_ai_embedding_vectors_768");
        Sql(32).Table.Should().Be("public.barako_ai_embedding_vectors_32");
    }

    [Fact]
    public void The_copy_replaces_a_row_only_when_the_document_is_newer_and_takes_the_time_from_the_document()
    {
        var copy = Sql().BackfillBatch;

        copy.Should().Contain("ON CONFLICT (tenant_id, id) DO UPDATE");
        copy.Should().Contain("WHERE barako_ai_embedding_vectors_768.updated_at < EXCLUDED.updated_at");
        copy.Should().Contain("u.data ->> 'UpdatedAt'", "the time is the document's, not the time of the copy");
        copy.Should().NotContain("now()");
    }

    [Fact]
    public void The_tenant_policy_block_alters_the_table_only_when_the_catalog_says_it_has_to()
    {
        var policy = Sql().SyncTenantPolicy;

        policy.Should().Contain("IF NOT is_on THEN").And.Contain("IF forced AND NOT is_forced THEN");
        policy.Should().Contain("IF is_forced THEN").And.Contain("IF is_on THEN");
    }

    [Fact]
    public void The_table_and_the_type_index_are_made_only_if_they_are_not_there()
    {
        Sql().CreateTypeIndex.Should().Be(
            "CREATE INDEX IF NOT EXISTS barako_ai_embedding_vectors_768_tenant_type_idx "
            + "ON public.barako_ai_embedding_vectors_768 (tenant_id, content_type)");
        Sql().CreateTable.Should().Contain("IF NOT EXISTS").And.Contain("extensions.vector(768)");
    }

    [Fact]
    public void The_tenant_policy_is_copied_from_a_document_table_and_removed_when_none_has_one()
    {
        var policy = Sql().SyncTenantPolicy;

        policy.Should().Contain("marten_tenant_isolation").And.Contain("FORCE ROW LEVEL SECURITY");
        policy.Should().Contain("'barako_ai_embedding_vectors_768'");
        policy.Should().Contain("NO FORCE ROW LEVEL SECURITY", "a database that does not enforce the tenant filter has no policy to copy");
    }

    [Fact]
    public void A_vector_is_written_with_a_point_for_the_decimal_separator_whatever_the_culture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            VectorSql.FormatVector([0.5f, -1.25f, 3f]).Should().Be("[0.5,-1.25,3]");
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Ids_are_written_as_a_uuid_array_of_guids_only()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        VectorSql.FormatIds([a, b]).Should().Be($"{{{a:D},{b:D}}}");
        VectorSql.FormatIds([]).Should().Be("{}");
    }

    [Theory]
    [InlineData("0.7.4", false)]
    [InlineData("0.8.0", true)]
    [InlineData("0.8.7", true)]
    [InlineData("0.10.0", true)]
    [InlineData("1.0.0", true)]
    [InlineData("0.8.0-dev", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("vector", false)]
    public void Pgvector_is_used_from_0_8_0_the_oldest_tested_version_and_compared_as_numbers(string? version, bool supported) =>
        VectorStartup.IsSupported(version).Should().Be(supported);
}
