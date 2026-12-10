using System.Reflection;
using barakoCMS.Infrastructure.Migrations;
using barakoCMS.Modules;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// Which migrations core and the modules ship, who owns each, and what a file may say about itself
/// (issue #901).
/// </summary>
public class ShippedMigrationTests
{
    private static readonly Assembly Core = typeof(ShippedMigrations).Assembly;

    private static readonly string[] ModuleOwned =
    [
        "4.2.0/stored-files-parent-index",
        "4.6.0/external-auth-identities",
        "4.8.0/external-auth-used-nonces",
        "5.0.0/pages-settings",
        "5.0.0/files-storage-settings",
        "5.1.0/915-external-auth-role-maps",
        "5.5.0/915-external-auth-provider-settings",
        "5.5.0/1270-external-auth-social-handoff",
        "6.0.0/import-stored-sheets",
        "6.0.0/import-jobs",
        "6.0.0/ai-reindex-jobs",
    ];

    /// <summary>
    /// The checksum of every migration file in a released version, as the ledgers out there hold it.
    /// </summary>
    /// <remarks>
    /// Add a line when a version is released. Never change one: a database that ran the file refuses
    /// to migrate while its recorded checksum differs from the shipped file's, so an edit here is an
    /// edit to every deployment's next upgrade. A further change is a new file.
    /// </remarks>
    private static readonly Dictionary<string, string> Released = new(StringComparer.Ordinal)
    {
        ["core/4.0.0/3.x-to-4.0"] = "d6beb5e32bb999d3cc080bcaba824bb1ce9b46ecc87d06232dd49564a69d232d",
        ["core/4.2.0/site-share-links"] = "9974c4ec184040c620a38d7a17836ee7dade898d3be612a9cabce36a58d18d54",
        ["Files/4.2.0/stored-files-parent-index"] = "b57a23197cbd344020625fae8df4c268d2c449639209e1d73b71ef37d2ff96be",
        ["core/4.2.0/user-normalized-identity"] = "9aa6abcce493754bff4c36277f391adb95b32c8892a848f5db47e53d9aaa923c",
        ["core/4.3.0/collection-syncs"] = "5e6bfbb5045bb318be0febd8722406d5b6aaf2f81319fbd4eabcdf19e0cdab95",
        ["core/4.3.0/marten-9-37-event-store-columns"] = "5d6df1963b0b8a32852f05dc53c9c3efdf6b992bb378fbb35403be51b66a9f24",
        ["core/4.4.0/marten-9-38-quick-append-events"] = "4ad71cedf652c705f6603a0f7de7fb6a7b4d8660b6e55a50d3b5c8156f20dae9",
        ["core/4.5.0/refresh-token-hash-index"] = "3ee5a9d53d0cdc0a85907dcb10a546a467deb3718f48376d07f5aa7040b40c3e",
        ["core/4.6.0/event-correlation-metadata"] = "0a14352be55a4384536624ffcf789daa8044096ffd5de88193b0f884a4e3530e",
        ["core/4.6.0/sensitivity-by-capability"] = "6d3a18f101477fcd92164695340f1e3f243ab6e00a0a8afbd2aa6b275af7b068",
        ["core/4.6.0/tenant-profile-to-site"] = "5dbaa5114defc5fd920d4fd05864bd454cb72080b75019f950a1ad6f53e1e277",
        ["ExternalAuth/4.6.0/external-auth-identities"] = "b8d8179181f7263374edc337f97e00b92fcd988f25524f148d90c55efda6dc08",
        ["core/4.7.0/membership-unique-user-tenant"] = "80f9d4e5fab5ab7b8053c47634fde7a3caabf6ed594f466949b4d2bb49e86303",
        ["core/4.7.0/tenant-policy-restore"] = "79195b3f5af298a2dc7fd457462f220da290046fdd15cb1dcc0988014d8d0758",
        ["ExternalAuth/4.8.0/external-auth-used-nonces"] = "3c5a28d80e303db280fee5124aa24073666476fd22fd5254fae1c3d3b20c7f5f",
        ["core/4.9.0/gapless-numbering"] = "546a734ce315e86e89aa05de8ad598f40825343001a73a958f6265bdbab88b5d",
        ["core/4.9.0/stations"] = "24c899bb202fbcef6316181dc965947e243cafd89a5d4b16ee9aa704f9dbabe5",
        ["core/5.0.0/blocks"] = "157480041989f0e2c94ecdabaab38be675f36090ba2f997a17581d3e7a624d96",
        ["core/5.0.0/field-changes"] = "ea34638b75ca37c5cf1e6363a07e685e9feb86e6c43d6f439c740af11efbbf0b",
        ["Files/5.0.0/files-storage-settings"] = "cdad1c10b7f0e90cc1a9c91b513260d78413b2abc25b03f05741e22aa37be7fd",
        ["core/5.0.0/marten-9-49-quick-append-events"] = "c7d141e0a1f987e0c7a44def68e64f51ab6f4b443e76f1d6b0826fbba1e72c04",
        ["Pages/5.0.0/pages-settings"] = "204e781e76d6adae347497950771293b05a55d65e19f9cd65743e0caf90a6181",
        ["core/5.0.0/role-tenancy"] = "1cdf8bea3d8efbd67134cfc02b154042e620cabe469b5b525c0059636c70be17",
        ["core/5.0.0/site-field-schemas"] = "982871901171d8bf8bae595987abe0d560b1e71771f6e0d57e721bdced3ee4ad",
        ["core/5.0.0/tenant-status"] = "158094c6e3234029157f411909efde433353c5ae00c73481ecb78f6ed67c8d52",
        ["core/5.1.0/1158-content-type-name-index-ignore-case"] = "2f131a9e9d0a65db5255ed7221a4e3896052639f4413e553f7c6c19450e22040",
        ["ExternalAuth/5.1.0/915-external-auth-role-maps"] = "8df8e9bb5661a91bcf896ee15dbe87b560bfa90d705d8d51cbf4967ff02b3507",
        ["core/5.1.0/seed-markers"] = "0635c09690d8d33fe92ef8189277aff93383d708ff9a28df5a75f4dbd65d421e",
        ["core/5.1.0/workflow-run-updated-at-index"] = "096c752f26b5372a0fc3b8858620742a80482d241f0242a0a5e1090f9c6dab0a",
        ["core/5.1.0/workflow-run-workflow-index"] = "588062405fa26596a8472b717f804c18d29e6495c2a7d570b9533a825f2e7024",
        ["core/5.1.0/event-headers"] = "68c7dc43fcbeb9a2c3c02612cf1996a75be8bf0f0a80bd6537d03c9f98c3c05a",
        ["core/5.2.0/898-accounts"] = "78b8366a747bbaf8a33128d7a242366886211395d48c4d7c56b88816db6cf42e",
        ["core/5.2.0/910-inbound-webhook-events"] = "96514e93595f69e06588ee266cb1d0376be8661898910a4bc27aef855225f710",
        ["core/5.2.0/action-link-uses"] = "5cb1eeda12dcc8fc801327f845e531c4c62285eae3ef3dcd6e50f89956341c5d",
        ["core/5.2.0/magic-link-tokens"] = "ab39ed40193ba3fed9de40089ee02496f012debaf11b9cad91abd9e4c7c03909",
        ["core/5.2.0/outbox-messages"] = "e19d42500768b05e6406ff2f4c614431f24b4790e95d217008532a0ec1dc6ee1",
        ["core/5.2.0/pending-builds"] = "a169671e0291d7153f383041f5d9faded2817d7bfbe7aad3fad5a7ba389763f2",
        ["core/5.2.0/signed-link-uses"] = "038b3f05443ea16918589b1bad1d11bc89311d406001e44794ade130c8fac426",
        ["core/5.2.0/workflow-schedule-claims"] = "51d6a157ef250942f01f3d4d5060fbdee32e9efee187f7551d7a42721e4f4371",
        ["core/5.3.0/945-account-content-types"] = "0c45c34c4bf1bbd4ceb84601a4283030f022a1c75f3988ae546fa7f5e53dbd54",
        ["core/5.3.0/98-locale-settings"] = "feb469f6ed7c50b4cbb368e1e3784b6551a68645e42d088d4802a4baabc0a77c",
        ["core/5.5.0/1280-tenant-domains"] = "cc9c0fc18afc4b0e09084448fb1d2e05ec2e877c8d3d28b2e630934fb712d7d1",
        ["core/5.5.0/896-tenant-settings"] = "d7fdba21ff90021f8b31f107a6e62710389b07bee5f61e565ba8b267f954d07d",
        ["core/5.5.0/906-service-principals"] = "65fc1292fdbec962d9fb4ba2f8d31e518f2e80da014d081060f7383cdf4cae3c",
        ["core/5.5.0/content-type-lower-index"] = "d61327dc12ea7b6940b54a078160d086299a546371fb1cf448ff6b31b4a284db",
        ["core/5.5.0/idempotency-created-at-index"] = "d47d2da286e3ffc362401a19a23038b07b55fc53e8607acb1af5b14c3f3e0b9c",
        ["core/5.5.0/user-groups"] = "288d995757941a906e729e02cd2d6c12214eb7a7fca400a2561fba9c58682a7d",
        ["core/5.5.0/workflow-missed-triggers"] = "8fe6d9e137bc426ee1a01d6a52f79221678c5bb5ccb6d6a3b95bfcbaba634c77",
        ["core/5.6.1/event-tenant-timestamp-index"] = "8f2871189564c018fbcd36a4d912e1ed030225fd272fec8c29b919da732f9011",
        ["core/5.6.1/marten-9-59-projection-floors"] = "be34246455cbdde1390159329bf9adcc4a9a64f66b2769bbc08b8cf69df4c5e5",
        ["core/5.6.1/site-fonts-schema"] = "7d904b41867affd324d2141f320f372e2e8ff1168affc1d29a26ed345735cb2b",
        ["core/5.7.2/workflow-run-content-status-tenant-index"] = "45a232374b304fa92d4ce54669c72a57bbe977f71c803012cc4372b608a4794e",
        ["core/5.7.2/workflow-run-status-tenant-index"] = "0a32eab8f277752b2ffb3e029305c12361d308f36f882806361a2a474fc61a41",
        ["core/5.7.2/workflow-run-workflow-status-tenant-index"] = "f4fd03182ba67853d97e752172ac35af3197a91982dc39d7de2ac21a644d387e",
        ["core/5.9.0/561-cdn-purge-settings"] = "d45af11cfc9aebfe23a16e1af552afbde1e7babf6f8feb6458e07625cece7f98",
        ["core/5.9.0/561-pending-cdn-purges"] = "e69873303169a3f176df9e55dafe7c90dbe6fcaef820cb490f3f6c5dee8716fc",
        ["core/5.9.0/module-seeded-types"] = "a9ee1b2bf5865d2d2eca91d74fcc228c34fa89646392ba60934a34fadcef0cc2",
        ["ExternalAuth/5.5.0/1270-external-auth-social-handoff"] = "187b21746f52fed4fa7d613a6ab155a6e27ba175b0852fde08f9297f3312dc9a",
        ["ExternalAuth/5.5.0/915-external-auth-provider-settings"] = "f10f22aacc47fba6f52349beae150b705ea93defc7ad4b1206ccaee89cbeaecb",
    };

    /// <summary>
    /// The scripts of the modules removed in 5.5.0 and 6.0.0, kept under migrations/removed so an existing
    /// database can still drop or roll back what they made. Core ships none of them, and none may be
    /// edited: the release notes point operators at these files.
    /// </summary>
    private static readonly Dictionary<string, string> Removed = new(StringComparer.Ordinal)
    {
        ["4.2.0/forms-public-forms.sql"] = "e009a277501a3651668df63a6e0ccb23b4e904f04e115ab0bd53324fbc7e92de",
        ["4.6.0/forms-email-verification.sql"] = "44e209551d9b71301fd29ef8e99cb56f64842cc18f31c724048399924bf1c4c0",
        ["4.6.0/rollback-forms-email-verification.sql"] = "050c75b40cb67f74a419ae1791408b8a5ca8d9b3254cb7e45a746e13f955019e",
        ["4.7.0/forms-tenant-policy-restore.sql"] = "fed503d62bd158382f74db7dea413a15f1ccb4ee3df25a9efec469a450e0dae3",
        ["4.7.0/rollback-forms-tenant-policy-restore.sql"] = "def5dbb35b0a8214f93e6463a2f42b5a3a747efe43de307030a60498dcf963f1",
        ["5.0.0/accounting-number-sequences.sql"] = "1b0c692e36b40fdebbe07a951be5c405e981d2eac6bfc7d58eed09d75194cd80",
        ["5.0.0/rollback-accounting-number-sequences.sql"] = "273e8ebc6967a9d28d9d7238ed2485d5efd21605b1f7418f13fcd1c58f80cf79",
        ["5.2.0/253-comments.sql"] = "6fa6040b649fb8de053d0a0562d0a4d9f67e6bb226484f2fa92cc279ba48375c",
        ["5.2.0/580-stock-reservations.sql"] = "9ef9947628be0b15a2d13b58778a42ffb4d400daa2709dd3faede73960eda970",
        ["5.2.0/585-documents.sql"] = "803bc108e5819f96927eb90a4d312b6db8df1afbafca9b92a1890f8da2eb1ccb",
        ["5.2.0/booking-resources.sql"] = "01aab1064f0fbefb9c7580d06a486338d258c25c91feb633579ae81910fe0a5b",
        ["5.2.0/contacts.sql"] = "2968c22f7a40931744606e374eaad261e7591eb7d6a9615119cb01a537f73abf",
        ["5.2.0/notifications.sql"] = "1b67a01b978c5a0ad72830510666f9753884bbc95d87b6d718acfb6d98724703",
        ["5.2.0/payments-attempts.sql"] = "8902981ecb6379ee7ab9b6abe2319fab9c437d8c98c03f5e75acea8308e11577",
        ["5.2.0/payments-events.sql"] = "861608b1ddb306ea7df2f7773ab09f944511dee6e5185e9902ace3864d410f20",
        ["5.2.0/payments-payable-types.sql"] = "9a858e1ac3deddf710beaac891c06e90506d0e4d9690bdc31ae232ab59afac72",
        ["5.2.0/report-definitions.sql"] = "ef0af931ee858f6b45c69fa330f0899881547aab3dcdc15c7b9765724eb0a4f1",
        ["5.2.0/rollback-253-comments.sql"] = "3f7ecc86dd65ecdfb0fc5e103d4ab56ff2260466b04ec166094617d47549498e",
        ["5.2.0/rollback-580-stock-reservations.sql"] = "70317766d8e763b22d2f56e5d5afb02749b3fe937a5dfbb979fa433b0f901c22",
        ["5.2.0/rollback-585-documents.sql"] = "0ff0749fb4a30403a516fc7e58cc8fd215bae0d33708fb211e5be0a9945c901d",
        ["5.2.0/rollback-booking-resources.sql"] = "fe4fa4c8ac2c925e9f942de9c577a0c1abf8b513804dcd83cf022e731bec9d63",
        ["5.2.0/rollback-contacts.sql"] = "0efe6a62bce2cd9ef51fb1fd983452fa126fe332b1daaf53d5ff55341c94afc6",
        ["5.2.0/rollback-notifications.sql"] = "d4ee29f08fa7998af349b11e93fffbbc6820b034cd62977a45340e55cf9c5545",
        ["5.2.0/rollback-payments-attempts.sql"] = "13b142333a97a5d175dcc69fb82ee09221603c545228b2bff12d039792168973",
        ["5.2.0/rollback-payments-events.sql"] = "477bf61455c7cdc81e423f3d3cf1d9722745d93fcf807870dfdcfccd388fcded",
        ["5.2.0/rollback-payments-payable-types.sql"] = "b550b1849c48034b87fef5c741e90e8a081fa11eec6207281c1b58484241517a",
        ["5.2.0/rollback-report-definitions.sql"] = "c84728e74ca1e0566e0534c73b6d2fc8676cbd5f893097406b65bb421c0fbd3d",
        ["5.2.0/rollback-scheduled-entries.sql"] = "594617d3fa337c980af816bbf79a4b2d4e4ddbd4f91cd2ae0423b438109199fc",
        ["5.2.0/scheduled-entries.sql"] = "5d53624df8efaf75dade91db2d193845524941866665ae9b39aab5b5f9a13249",
        ["5.3.0/accounting-journal-lifecycle.sql"] = "9729574df1abebb11b7e8e5f27e826053f8abf4d22ac71b7379b9bf41f918d29",
        ["5.3.0/accounting-mappings.sql"] = "aa1c2f31888dd847149609343ba3e03b0a04f6aa6af17669f27d9d3143c3c1d5",
        ["5.3.0/252-tagging.sql"] = "bf0bb73ee9191fe00ebfc54d302cb9867fe589a934d0bf6e8d78add6323999fc",
        ["5.3.0/833-services.sql"] = "763e0ea446188d93a8b0876c49665eb67f76e5fa729afe4dda7bc31001171411",
        ["5.3.0/rollback-252-tagging.sql"] = "604056f74deaaa0fd488a6ec4ed17ea0032712c9ba960e83e9ee60b99037d986",
        ["5.3.0/rollback-833-services.sql"] = "b5995cf3a2485eb5a7990dda41d5533f2173a036b860938d1baea9a1aa0311d9",
        ["5.3.0/rollback-accounting-mappings.sql"] = "70d66e124727ce4cd199759d8c3e3f587b6be304d53c3047865fc05829a06fa6",
        ["drop/accounting.sql"] = "f7ab63fb6821caea3ced16372a85d28c86b6ea41777722f8551967797470cbcc",
        ["drop/booking.sql"] = "6950429f131b3ba7055447786eb622f4794725bd0d5e5cdcd5e9d631c3fe74fc",
        ["drop/comments.sql"] = "7bffd7a032b8547c3984cec13fd68aaea11297217d59bf4f75781de574080a07",
        ["drop/contacts.sql"] = "15ad49d480f8fa5be8f6be82cb5ecea04a94a4bdd5678b99b03b7cad631b1966",
        ["drop/devicetrust.sql"] = "6ea0b8e570bf3bcde6e3efa86fdcd4b706b14aa098ad1bd6f2cd8483773ea963",
        ["drop/documents.sql"] = "0d04968640c740d3b542a7e86f4a9993d4c7a08a348560530c90a22244117221",
        ["drop/forms.sql"] = "289adb18c18fa670d7bb9352956e8d6ddc4e9bbe82884760ce37242ad876e167",
        ["drop/notifications.sql"] = "ee6d38df87d2164836aea6f6690bbdca4c66b32e00d3753351af023f7f7d4610",
        ["drop/payments.sql"] = "b4338ac986a45e6b553dbf1b6790003ec066288609e3bffefb3f980331a8dc3b",
        ["drop/pwa.sql"] = "ca562f97a6746733e69222203e2da8efe00f6d68c6c502c8ffdb0a3dd65afe06",
        ["drop/reports.sql"] = "c6f483f31720661cc95a3b1ebd05037630f47947c9206e75aa325252aa9ca708",
        ["drop/scheduling.sql"] = "0fe7bfb942b4aa6e393f83606fd25791022095f1f8bfd67a770496fa64a6e3c6",
        ["drop/services.sql"] = "32ac427905f15ea19d05d81a3f0f10e8f83e6ea229236d0198c0f887030b96af",
        ["drop/stock-reservations.sql"] = "f55bd3458f9cfd2f372eb8e04f5af6eedeaa06ab624eb51c6f6555b0b6b58f6e",
        ["drop/tagging.sql"] = "b002ddb6009f651968b0014b1a32e4bc341f955e51c7afca982f05d0eac222d4",
    };

    private static IReadOnlyList<ShippedMigration> FirstParty() =>
        ShippedMigrations.Discover(
        [
            new BarakoCMS.AI.AiModule(),
            new BarakoCMS.Files.FilesModule(),
            new BarakoCMS.ExternalAuth.ExternalAuthModule(),
            new BarakoCMS.Import.ImportModule(),
            new BarakoCMS.Pages.PagesModule(),
        ]);

    private sealed class SecondOwnerOfTheFilesAssembly : IBarakoModule
    {
        public string Name => "Second Owner";

        public IEnumerable<Assembly> SchemaAssemblies =>
            [GetType().Assembly, typeof(BarakoCMS.Files.FilesModule).Assembly];
    }

    /// <summary>
    /// The embed is a glob, so the files on disk are the expectation: a file another change adds
    /// under <c>migrations/&lt;version&gt;/</c> is on both sides of this without an edit here.
    /// </summary>
    [Fact]
    public void Core_ships_every_forward_file_under_migrations_except_the_ones_a_module_ships()
    {
        var root = Path.Combine(RepoPaths.Root, "migrations");
        var onDisk = Directory.GetFiles(root, "*.sql", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.StartsWith("tenancy/", StringComparison.Ordinal))
            .Where(path => !path.StartsWith("removed/", StringComparison.Ordinal))
            .Where(path => !Path.GetFileName(path).StartsWith("rollback-", StringComparison.Ordinal))
            .Select(path => path[..^".sql".Length])
            .Except(ModuleOwned)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

        var shipped = ShippedMigrations.FromAssembly(ShippedMigrations.CoreOwner, Core)
            .Select(m => m.Id)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

        onDisk.Count.Should().BeGreaterThanOrEqualTo(7, "seven core files were released before the ledger");
        shipped.Should().Equal(onDisk);
        shipped.Should().Contain("4.0.0/3.x-to-4.0");
        shipped.Should().NotContain(id => id.Contains("rollback"), "db-migrate never runs a rollback");
    }

    /// <summary>
    /// The scripts under migrations/removed are what the release notes tell an operator to
    /// run. Core ships none of them, and each is pinned so a later edit is a decision.
    /// </summary>
    [Fact]
    public void The_removed_module_scripts_are_not_shipped_and_are_unchanged()
    {
        var root = Path.Combine(RepoPaths.Root, "migrations", "removed");
        var onDisk = Directory.GetFiles(root, "*.sql", SearchOption.AllDirectories)
            .ToDictionary(
                path => Path.GetRelativePath(root, path).Replace('\\', '/'),
                path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(File.ReadAllText(path).Replace("\r\n", "\n").Replace('\r', '\n'))))
                    .ToLowerInvariant());

        onDisk.Keys.OrderBy(k => k, StringComparer.Ordinal).Should().Equal(Removed.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var (key, checksum) in Removed)
            onDisk[key].Should().Be(checksum, $"{key} was edited after it was released");

        ShippedMigrations.FromAssembly(ShippedMigrations.CoreOwner, Core)
            .Select(m => m.Id)
            .Should().NotContain(id => id.Contains("removed"), "core does not run the scripts of a removed module");
    }

    [Fact]
    public void A_module_migration_ships_in_the_module_and_is_owned_by_it()
    {
        IBarakoModule[] modules =
        [
            new BarakoCMS.AI.AiModule(),
            new BarakoCMS.Files.FilesModule(),
            new BarakoCMS.ExternalAuth.ExternalAuthModule(),
            new BarakoCMS.Import.ImportModule(),
            new BarakoCMS.Pages.PagesModule(),
        ];

        var all = ShippedMigrations.Discover(modules);
        var coreOnly = ShippedMigrations.Discover([]);

        var owned = all.Where(m => m.Owner != ShippedMigrations.CoreOwner).Select(m => m.Key).ToList();
        owned.Should().Equal(
            "AI/6.0.0/ai-reindex-jobs",
            "ExternalAuth/4.6.0/external-auth-identities",
            "ExternalAuth/4.8.0/external-auth-used-nonces",
            "ExternalAuth/5.1.0/915-external-auth-role-maps",
            "ExternalAuth/5.5.0/1270-external-auth-social-handoff",
            "ExternalAuth/5.5.0/915-external-auth-provider-settings",
            "Files/4.2.0/stored-files-parent-index",
            "Files/5.0.0/files-storage-settings",
            "Import/6.0.0/import-jobs",
            "Import/6.0.0/import-stored-sheets",
            "Pages/5.0.0/pages-settings");
        coreOnly.Count.Should().BeGreaterThanOrEqualTo(7, "seven core files were released before the ledger");
        coreOnly.Should().HaveCount(all.Count - owned.Count, "a module that is not enabled contributes nothing");
        coreOnly.Should().OnlyContain(m => m.Owner == ShippedMigrations.CoreOwner);
        coreOnly.Select(m => m.Id).Should().NotIntersectWith(ModuleOwned, "core must not also ship a module's file");
    }

    [Fact]
    public void Core_runs_first_and_each_owner_runs_in_version_then_name_order()
    {
        ShippedMigration At(string owner, string path) => ShippedMigrations.Parse(owner, path, "select 1;");

        var ordered = ShippedMigrations.InRunOrder(
        [
            At("Alpha", "1.0.0/b.sql"),
            At("core", "4.10.0/a.sql"),
            At("core", "4.9.0/z.sql"),
            At("Alpha", "1.0.0/a.sql"),
            At("core", "4.9.0/b.sql"),
        ]);

        ordered.Select(m => m.Key).Should().Equal(
            "core/4.9.0/b",
            "core/4.9.0/z",
            "core/4.10.0/a",
            "Alpha/1.0.0/a",
            "Alpha/1.0.0/b");
    }

    /// <summary>
    /// The rule that keeps an existing deployment safe on its first run: a file released before the
    /// ledger may already have been applied by hand, so it has to be able to tell.
    /// </summary>
    [Fact]
    public void Every_file_released_before_the_ledger_says_when_to_skip_it()
    {
        var preLedger = ShippedMigrations
            .Discover([new BarakoCMS.Files.FilesModule()])
            .Where(m => Version.Parse(m.Version) < new Version(4, 6, 0))
            .ToList();

        preLedger.Should().HaveCount(8);
        preLedger.Should().OnlyContain(m => m.SkipWhen != null);
        preLedger.Where(m => !m.Transactional).Select(m => m.Key).Should().Equal(
            new[] { "Files/4.2.0/stored-files-parent-index" },
            "that file builds its index CONCURRENTLY, and no other pre-ledger file does");
    }

    /// <summary>
    /// The gate for "a released migration is never edited". Released means the version folder is not
    /// above core's own version, which the release commit sets: so the release that ships a new
    /// folder fails here until its files are pinned, and from then on an edit to one fails here
    /// instead of at somebody's deploy.
    /// </summary>
    [Fact]
    public void A_released_migration_file_has_not_been_edited()
    {
        var core = Core.GetName().Version!;
        var releasedThrough = new Version(core.Major, core.Minor, core.Build);
        var shipped = FirstParty();
        var released = shipped.Where(m => Version.Parse(m.Version) <= releasedThrough).ToList();

        var problems = new List<string>();
        foreach (var migration in released)
        {
            if (!Released.TryGetValue(migration.Key, out var pinned))
            {
                problems.Add($"{migration.Key} is in a released version and is not pinned. Add to Released: "
                    + $"[\"{migration.Key}\"] = \"{migration.Checksum}\",");
            }
            else if (pinned != migration.Checksum)
            {
                problems.Add($"{migration.Key} was edited after it was released (pinned {pinned}, now {migration.Checksum}). "
                    + "Put the file back and add a new migration file for the change.");
            }
        }

        problems.AddRange(Released.Keys
            .Except(shipped.Select(m => m.Key))
            .Select(key => $"{key} is pinned as released and is no longer shipped. A released migration is not removed, renamed or moved to another owner."));

        releasedThrough.Should().BeGreaterThanOrEqualTo(new Version(4, 5, 0), "core's assembly version is what marks a folder as released");
        released.Count.Should().BeGreaterThanOrEqualTo(10, "ten files were released before the ledger");
        problems.Should().BeEmpty(
            "a released migration file is never edited, comments included: every database that ran it would refuse "
            + "to migrate until someone ran db-migrate --record by hand");
    }

    /// <summary>
    /// A database migrated by hand has no ledger, so its first run executes every file that has no
    /// skip query. A file added from 4.6.0 on therefore has to carry one, or say in so many words that
    /// a second run is harmless.
    /// </summary>
    [Fact]
    public void Every_file_added_since_the_ledger_says_what_happens_where_its_change_is_already_in_place()
    {
        var silent = FirstParty()
            .Where(m => Version.Parse(m.Version) >= new Version(4, 6, 0))
            .Where(m => !m.SafeWhereAlreadyApplied)
            .Select(m => m.Key)
            .ToList();

        silent.Should().BeEmpty(
            "each of these needs a `-- barako:skip-when: <query>` line, or `-- barako:rerunnable` if running it twice "
            + "changes nothing (docs/migrations.md, \"Writing a migration file\")");
    }

    // The control for the test above: without it, a rule that flags nothing passes on an empty list.
    [Fact]
    public void A_file_with_neither_a_skip_query_nor_a_rerunnable_line_is_the_one_that_rule_flags()
    {
        var bare = ShippedMigrations.Parse("core", "4.6.0/bare.sql", "update public.things set n = n + 1;");
        var vouched = ShippedMigrations.Parse("core", "4.6.0/vouched.sql", "-- barako:rerunnable\ncreate table if not exists public.things (n int);");
        var guarded = ShippedMigrations.Parse("core", "4.6.0/guarded.sql", "-- barako:skip-when: select true\nselect 1;");

        bare.SafeWhereAlreadyApplied.Should().BeFalse();
        bare.Rerunnable.Should().BeFalse();
        vouched.SafeWhereAlreadyApplied.Should().BeTrue();
        vouched.Rerunnable.Should().BeTrue();
        guarded.SafeWhereAlreadyApplied.Should().BeTrue();
    }

    [Fact]
    public void Two_enabled_modules_cannot_both_own_one_assemblys_migrations()
    {
        IBarakoModule[] modules = [new BarakoCMS.Files.FilesModule(), new SecondOwnerOfTheFilesAssembly()];

        var act = () => ShippedMigrations.Discover(modules);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Files").And.Contain("Second Owner");
    }

    [Fact]
    public void The_checksum_ignores_line_endings_and_nothing_else()
    {
        var unix = ShippedMigrations.Parse("core", "4.6.0/a.sql", "select 1;\nselect 2;\n");
        var windows = ShippedMigrations.Parse("core", "4.6.0/a.sql", "select 1;\r\nselect 2;\r\n");
        var edited = ShippedMigrations.Parse("core", "4.6.0/a.sql", "select 1;\nselect 3;\n");

        windows.Checksum.Should().Be(unix.Checksum, "a checkout with CRLF is the same file");
        edited.Checksum.Should().NotBe(unix.Checksum);
        unix.Checksum.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void A_file_states_its_skip_query_and_whether_it_needs_a_transaction()
    {
        var plain = ShippedMigrations.Parse("core", "4.6.0/plain.sql", "-- an ordinary comment\nselect 1;");
        var marked = ShippedMigrations.Parse("Files", "4.6.0\\marked.sql",
            "-- barako:skip-when: select to_regclass('public.x') is not null\n-- barako:no-transaction\nselect 1;");

        plain.SkipWhen.Should().BeNull();
        plain.Transactional.Should().BeTrue();
        marked.SkipWhen.Should().Be("select to_regclass('public.x') is not null");
        marked.Transactional.Should().BeFalse();
        marked.Key.Should().Be("Files/4.6.0/marked", "a resource built on Windows carries a backslash");
    }

    [Theory]
    [InlineData("core", "4.6.0/a.sql", "-- barako:skip-wen: select true\nselect 1;", "does not know")]
    [InlineData("core", "4.6.0/a.sql", "-- barako:skip-when: select true\n-- barako:skip-when: select false\nselect 1;", "more than one")]
    [InlineData("core", "4.6.0/a.sql", "-- barako:skip-when:\nselect 1;", "empty")]
    [InlineData("core", "4.6.0/a.sql", "-- barako:no-transaction\ncreate index concurrently i on t (c);", "neither a skip-when query nor")]
    [InlineData("core", "tenancy/001-app-role.sql", "select 1;", "is not named")]
    [InlineData("core", "4.6/a.sql", "select 1;", "is not named")]
    [InlineData("core", "4.6.0/nested/a.sql", "select 1;", "is not named")]
    [InlineData("a/b", "4.6.0/a.sql", "select 1;", "no slash")]
    public void A_file_this_build_cannot_place_is_refused_not_guessed_at(string owner, string path, string sql, string expected)
    {
        var act = () => ShippedMigrations.Parse(owner, path, sql);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(expected);
    }

}
