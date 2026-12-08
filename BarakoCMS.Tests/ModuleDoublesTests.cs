using barakoCMS.Core.Interfaces;
using barakoCMS.Modules;
using BarakoCMS.Testing.Doubles;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The in-memory contexts <c>BarakoCMS.Testing</c> gives a module author, used on the hook and the
/// seeder this project already has for a module that names no persistence type. No host and no
/// database: this is the unit test a module author can now write.
/// </summary>
public class ModuleDoublesTests
{
    private const string Type = "doubleprobe";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_hook_reads_the_other_entries_through_the_reader_and_refuses_a_repeated_code()
    {
        var hook = new NoMartenProbeHook(Type);
        var context = new InMemoryContentHookContext(Type) { Data = new() { ["Code"] = "A-1" } };
        context.Reader.Add(Type, new() { ["Code"] = "A-1" });
        context.Reader.Add("someothertype", new() { ["Code"] = "A-1" });

        var errors = await hook.BeforeSaveAsync(context, Ct);

        errors.Should().ContainSingle().Which.Should().Contain("A-1");
        context.Data.Should().ContainKey("Checked", "a hook may change the data it is given");
    }

    [Fact]
    public async Task A_hook_does_not_refuse_an_entry_that_is_the_one_already_holding_the_code()
    {
        var hook = new NoMartenProbeHook(Type);
        var existing = Guid.NewGuid();
        var reader = new InMemoryContentReader();
        reader.Add(Type, new() { ["Code"] = "A-1" }, existing);
        var context = new InMemoryContentHookContext(Type)
        {
            Data = new() { ["Code"] = "A-1" },
            EntryId = existing,
            IsCreate = false,
            Reader = reader,
        };

        (await hook.BeforeSaveAsync(context, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_hook_that_takes_a_lock_is_seen_to_ask_for_it()
    {
        var context = new InMemoryContentHookContext(Type);

        await new NoMartenLockHook(Type, "doubleprobe:key").BeforeSaveAsync(context, Ct);

        context.Locks.Should().Equal("doubleprobe:key");
    }

    [Fact]
    public async Task Stored_documents_are_loaded_back_and_an_empty_id_is_filled_in()
    {
        var context = new InMemoryContentHookContext(Type);
        var document = new ProbeDocument { Name = "kept" };

        ((IContentHookContext)context).Store(document);

        document.Id.Should().NotBe(Guid.Empty);
        (await ((IContentHookContext)context).LoadAsync<ProbeDocument>(document.Id, Ct)).Should().BeSameAs(document);
        (await ((IContentHookContext)context).LoadAsync<ProbeDocument>(Guid.NewGuid(), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task A_seeder_adds_its_content_type_and_role_once()
    {
        var roleId = Guid.NewGuid();
        var module = new NoMartenProbeModule(Type, "probe-role", roleId);
        var context = new InMemoryModuleSeedContext();

        await module.SeedAsync(context, Ct);
        module.ContentTypeAdded.Should().BeTrue();
        module.RoleAdded.Should().BeTrue();

        await module.SeedAsync(context, Ct);
        module.ContentTypeAdded.Should().BeFalse("a seed is idempotent, and the context says so");
        module.RoleAdded.Should().BeFalse();
        context.Reader.ContentTypes.Should().ContainSingle(t => t.Name == Type);
        context.Roles.Should().ContainSingle(r => r.Id == roleId);
    }

    [Fact]
    public async Task Content_a_seed_creates_is_found_by_a_later_read_in_the_same_seed()
    {
        var context = new InMemoryModuleSeedContext();
        var id = Guid.NewGuid();

        await ((IModuleSeedContext)context).Writer.CreateAsync(
            new barakoCMS.Events.ContentCreated(
                id, Type, new() { ["Code"] = "B-1" }, barakoCMS.Models.ContentStatus.Draft, Guid.Empty, null,
                barakoCMS.Models.SensitivityLevel.Public, DateTime.UtcNow), Ct);

        (await context.Reader.CountAsync(Type, Ct)).Should().Be(1);
        (await context.Reader.GetAsync(id, Ct))!.Data["Code"].Should().Be("B-1");
    }
}
