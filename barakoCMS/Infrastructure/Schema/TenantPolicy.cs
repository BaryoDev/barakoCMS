namespace barakoCMS.Infrastructure.Schema;

/// <summary>The tenant policy of a table the schema declares beside Marten's, following the tenant wall.</summary>
internal static class TenantPolicy
{
    public const string Name = "marten_tenant_isolation";

    /// <summary>The policy the content table has with the wall on, or its removal with the wall off.</summary>
    /// <param name="table">The table with its schema.</param>
    /// <param name="tenantSetting">The setting the policy reads, or null with the tenant wall off.</param>
    public static string Sql(string table, string? tenantSetting)
    {
        if (tenantSetting is null)
        {
            return $"""
                DROP POLICY IF EXISTS {Name} ON {table};
                ALTER TABLE {table} NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE {table} DISABLE ROW LEVEL SECURITY;
                """;
        }

        var bound = $"tenant_id = (select current_setting('{tenantSetting.Replace("'", "''", StringComparison.Ordinal)}'))";
        return $"""
            ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {table} FORCE ROW LEVEL SECURITY;
            DROP POLICY IF EXISTS {Name} ON {table};
            CREATE POLICY {Name} ON {table} USING ({bound}) WITH CHECK ({bound});
            """;
    }
}
