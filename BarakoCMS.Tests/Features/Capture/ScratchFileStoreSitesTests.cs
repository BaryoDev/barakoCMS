using System.Security.Claims;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// The sites that tell "no file store" or "no such file" by the store they were handed, handed the file store of a
/// scratch scope. On a host with a real store a scratch tenant holds no files, so each answers as it does for a file
/// the real store does not hold. On a host with no file module the scratch scope keeps core's own store, so each
/// answers as it does on the host.
/// </summary>
public class ScratchFileStoreSitesTests
{
    private const string Type = "gallery";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ContentTypeDefinition Schema = new()
    {
        Id = Guid.NewGuid(),
        Name = Type,
        DisplayName = "Gallery",
        Fields = [new FieldDefinition { Name = "Cover", DisplayName = "Cover", Type = "file" }],
    };

    private static ScratchFileStore Scratch() => new(new OutboundCapture(new TenantContext { Slug = ScratchTenants.NewSlug() }));

    private static ClaimsPrincipal Caller() => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "test"));

    private static async Task<string[]> WriteAsync(IFileStore store, ClaimsPrincipal? caller)
    {
        var data = new Dictionary<string, object> { ["Cover"] = Guid.NewGuid().ToString() };
        var (valid, errors) = await new ContentValidatorService(null!, store).ValidateFieldsAsync(Schema, Type, data, null, caller);
        valid.Should().BeFalse();
        return [.. errors];
    }

    [Fact]
    public async Task An_entry_write_naming_a_file_is_refused_in_a_scratch_scope_as_a_real_store_that_does_not_hold_it_refuses_it()
    {
        var real = await WriteAsync(new FakeFileStore(), Caller());

        (await WriteAsync(Scratch(), Caller())).Should().Equal(real).And.ContainSingle().Which.Should().Contain("takes the id of a stored file you may use");
        (await WriteAsync(Scratch(), null)).Should().Equal(await WriteAsync(new FakeFileStore(), null));
    }

    [Fact]
    public async Task An_entry_write_naming_a_file_on_a_host_with_no_file_module_is_refused_in_a_scratch_scope_as_on_the_host()
    {
        using var provider = OutboundCaptureCheckTests.Boot().BuildServiceProvider();
        using var scratch = provider.CreateScopeForTenant(ScratchTenants.NewSlug());
        using var real = provider.CreateScopeForTenant("acme");

        var inScratch = await WriteAsync(scratch.ServiceProvider.GetRequiredService<IFileStore>(), Caller());
        var onHost = await WriteAsync(real.ServiceProvider.GetRequiredService<IFileStore>(), Caller());

        inScratch.Should().Equal(onHost).And.ContainSingle().Which.Should().Contain("no module that stores files is enabled");
    }

    private static async Task<EmailAttachments.Resolution> ResolveAsync(IFileStore store)
    {
        var id = Guid.NewGuid();
        var content = new Content { Id = Guid.NewGuid(), ContentType = Type, Data = new Dictionary<string, object> { ["Doc"] = id.ToString() } };

        return await EmailAttachments.ResolveAsync("{{data.Doc}}", content, store, EmailAttachmentLimits.Default, null, Ct);
    }

    [Fact]
    public async Task An_email_attachment_is_refused_in_a_scratch_scope_as_a_real_store_that_does_not_hold_it_refuses_it()
    {
        var real = await ResolveAsync(new FakeFileStore());
        var inScratch = await ResolveAsync(Scratch());

        inScratch.Files.Should().BeEmpty();
        inScratch.Refusal.Should().NotBeNull();
        inScratch.Refusal!.Retryable.Should().BeFalse().And.Be(real.Refusal!.Retryable);
        inScratch.Refusal.Error.Should().Be(real.Refusal.Error);
    }

    [Fact]
    public async Task An_email_attachment_on_a_host_with_no_file_module_is_refused_in_a_scratch_scope_as_on_the_host()
    {
        using var provider = OutboundCaptureCheckTests.Boot().BuildServiceProvider();
        using var scratch = provider.CreateScopeForTenant(ScratchTenants.NewSlug());
        using var real = provider.CreateScopeForTenant("acme");

        var inScratch = await ResolveAsync(scratch.ServiceProvider.GetRequiredService<IFileStore>());
        var onHost = await ResolveAsync(real.ServiceProvider.GetRequiredService<IFileStore>());

        inScratch.Refusal!.Error.Should().Be(onHost.Refusal!.Error).And.Contain("No module that stores files is enabled");
    }

    [Fact]
    public async Task Reading_many_files_for_a_response_finds_none_in_a_scratch_scope_and_the_clean_up_has_nothing_to_erase()
    {
        var store = Scratch();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

        (await FileFieldResolver.ReadAsync(store, ids, null, Ct)).Should().BeEmpty();
        (await FileFieldResolver.ReadAsync(store, ids, Caller(), Ct)).Should().BeEmpty();
        store.CanEraseAll.Should().BeTrue();
        (await store.EraseAllAsync(500, [], Ct)).Removed.Should().Be(0);
    }

    [Fact]
    public async Task The_scratch_store_cannot_import_a_file_so_an_import_into_a_scratch_scope_skips_files()
    {
        IFileStore store = Scratch();

        store.CanImport.Should().BeFalse();
        var import = () => store.ImportAsync(new FileToImport
        {
            Id = Guid.NewGuid(), Content = new MemoryStream([1, 2, 3]), FileName = "a.txt", ExpectedBytes = 3, ExpectedSha256 = new string('0', 64),
        }, Ct);
        await import.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task Every_read_of_the_scratch_store_finds_nothing_and_every_write_is_refused()
    {
        var store = Scratch();
        var id = Guid.NewGuid();
        var caller = Caller();

        (await store.FindPublicAsync(id, Ct)).Should().BeNull();
        (await store.OpenPublicAsync(id, Ct)).Should().BeNull();
        (await store.PublicUrlAsync(id, Ct)).Should().BeNull();
        (await store.FindAsync(id, caller, Ct)).Should().BeNull();
        (await store.OpenAsync(id, caller, Ct)).Should().BeNull();
        (await store.FindForRunAsync(id, Ct)).Should().BeNull();
        (await store.OpenForRunAsync(id, Ct)).Should().BeNull();
        (await store.FindPublicManyAsync([id], Ct)).Should().BeEmpty();
        (await store.FindManyAsync([id], caller, Ct)).Should().BeEmpty();

        var save = () => store.SaveAsync(new FileToStore { Content = new MemoryStream([1, 2, 3]), FileName = "a.txt", ContentType = "text/plain" }, Ct);
        var delete = () => store.DeleteAsync(id, caller, false, Ct);
        await save.Should().ThrowAsync<InvalidOperationException>().WithMessage(ScratchFileStore.Message);
        await delete.Should().ThrowAsync<InvalidOperationException>().WithMessage(ScratchFileStore.Message);
    }

    [Fact]
    public async Task A_refused_write_is_still_recorded_as_an_item_with_the_name_the_type_and_the_size_and_never_the_bytes()
    {
        var capture = new OutboundCapture(new TenantContext { Slug = ScratchTenants.NewSlug() });
        var store = new ScratchFileStore(capture);

        var save = () => store.SaveAsync(new FileToStore { Content = new MemoryStream([1, 2, 3]), FileName = "a.txt", ContentType = "text/plain" }, Ct);
        await save.Should().ThrowAsync<InvalidOperationException>();

        var item = capture.Items.Should().ContainSingle().Subject;
        item.Kind.Should().Be("file");
        item.Fields.Should().Equal(new Dictionary<string, string?> { ["name"] = "a.txt", ["contentType"] = "text/plain", ["size"] = "3" });
    }
}
