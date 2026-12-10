using System.Text.RegularExpressions;
using BarakoCMS.AI;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// <c>scripts/restore-check.sh</c> makes the AI module's table with statements of its own, because the
/// core host does not load the module. These hold them to the module's, so the restore proves the table
/// the module really makes (#621).
/// </summary>
public class VectorRestoreCheckScriptTests
{
    private static string Script => File.ReadAllText(Path.Combine(RepoPaths.Root, "scripts", "restore-check.sh"));

    private static string Squash(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    [Fact]
    public void The_script_runs_on_the_pgvector_image_the_compose_files_pin()
    {
        var compose = File.ReadAllText(Path.Combine(RepoPaths.Root, "docker-compose.yml"));
        var pinned = Regex.Match(compose, @"pgvector/pgvector:pg16@sha256:[0-9a-f]{64}").Value;

        pinned.Should().NotBeEmpty();
        Script.Should().Contain(pinned).And.NotContain("postgres:16-alpine");
    }

    [Fact]
    public void The_table_and_its_indexes_are_the_ones_the_module_makes()
    {
        var sql = new VectorSql("extensions", "public", 768);
        var script = Squash(Script);

        script.Should().Contain(Squash(sql.CreateTable));
        script.Should().Contain(Squash(sql.CreateTypeIndex));
        script.Should().Contain(Squash(sql.CreateHnswIndex.Replace(" CONCURRENTLY", string.Empty)));
    }

    [Fact]
    public void The_script_proves_the_row_the_index_and_the_policy_come_back()
    {
        Script.Should().Contain("VECTORS_BEFORE").And.Contain("VECTORS_AFTER");
        Script.Should().Contain("barako_ai_embedding_vectors_768_embedding_hnsw");
        Script.Should().Contain("pg_policies where tablename = 'barako_ai_embedding_vectors_768'");
    }
}
