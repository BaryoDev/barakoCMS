using barakoCMS.Modules;
using barakoCMS.Features.Modules.List;
using barakoCMS.Models;
using barakoCMS.Features.Screens;
using barakoCMS.Infrastructure.Auth;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests.Features.Screens;

/// <summary>The numbers and names a stored screen shares with a module screen, and the capability that guards it.</summary>
public class ScreenContractPinTests
{
    [Fact]
    public void The_limits_are_the_ones_module_screens_have_and_the_two_new_ones_are_100_and_20()
    {
        ScreenLimits.Fields.Should().Be(ModuleCatalogue.MaxScreenFields).And.Be(50);
        ScreenLimits.Actions.Should().Be(ModuleCatalogue.MaxScreenActions).And.Be(10);
        ScreenLimits.TextLength.Should().Be(ModuleCatalogue.MaxScreenTextLength).And.Be(60);
        ScreenLimits.ScreensPerTenant.Should().Be(100);
        ScreenLimits.RolesPerScreen.Should().Be(20);
    }

    [Fact]
    public void Manage_screens_is_known_held_by_admin_by_default_and_not_grantable_to_an_api_key_scope()
    {
        SystemCapabilities.Known.Should().Contain(SystemCapabilities.ManageScreens);
        SystemCapabilities.DefaultsFor("Admin").Should().Contain(SystemCapabilities.ManageScreens);
        CapScopes.IsDenied(SystemCapabilities.ManageScreens).Should().BeTrue();
        SystemCapabilities.ManageScreens.Should().Be("manage_screens");
    }

    [Fact]
    public void A_stored_screen_answers_with_the_properties_of_a_module_screen_summary_in_the_same_order_and_roles_and_tiles_come_last()
    {
        var module = typeof(ModuleScreenSummary).GetProperties().Select(p => p.Name).ToList();
        var all = typeof(ScreenResponse).GetProperties().Select(p => p.Name).ToList();
        var stored = all.Where(n => n != nameof(ScreenResponse.Roles) && n != nameof(ScreenResponse.Tiles)).ToList();

        module.Should().NotBeEmpty();
        stored.Should().Equal(module);
        all.TakeLast(2).Should().Equal(nameof(ScreenResponse.Roles), nameof(ScreenResponse.Tiles));
    }

    [Fact]
    public void A_stored_screen_field_and_a_module_screen_field_answer_the_same_property_names_in_the_same_order()
    {
        var module = typeof(ModuleScreenFieldSummary).GetProperties().Select(p => p.Name).ToList();
        var stored = typeof(ScreenFieldResponse).GetProperties().Select(p => p.Name).ToList();

        module.Should().Contain("Options");
        stored.Should().Equal(module);
    }

    [Fact]
    public void A_stored_option_has_the_properties_of_a_module_option()
    {
        var module = typeof(ModuleScreenOptionSummary).GetProperties().Select(p => p.Name).ToList();
        var stored = typeof(ScreenOptionResponse).GetProperties().Select(p => p.Name).ToList();

        module.Should().Equal("Value", "Label");
        stored.Should().Equal(module);
    }

    [Fact]
    public void A_screen_action_has_the_properties_of_a_module_action_and_then_its_kind_and_target()
    {
        var module = typeof(ModuleScreenActionSummary).GetProperties().Select(p => p.Name).ToList();
        var stored = typeof(ScreenActionResponse).GetProperties().Select(p => p.Name).ToList();

        module.Should().NotBeEmpty();
        stored.Should().Equal([.. module, "Kind", "Target"]);
    }

    [Fact]
    public void A_stored_parameter_and_link_have_the_properties_of_a_module_parameter_and_link()
    {
        static List<string> Names(Type type) => type.GetProperties().Select(p => p.Name).ToList();

        Names(typeof(ScreenParameterResponse)).Should().Equal(Names(typeof(ModuleScreenParameterSummary)))
            .And.Equal("Name", "Type", "Label", "Default", "Required", "Choices", "ChoicesRoute");
        Names(typeof(ScreenLinkResponse)).Should().Equal(Names(typeof(ModuleScreenLinkSummary)))
            .And.Equal("Name", "Label", "Screen", "Values");
        Names(typeof(ScreenLinkValueResponse)).Should().Equal(Names(typeof(ModuleScreenLinkValueSummary)))
            .And.Equal("Target", "Field");
    }

    [Fact]
    public void A_stored_stat_has_the_properties_of_a_module_stat_and_stats_come_last_on_a_screen()
    {
        static List<string> Names(Type type) => type.GetProperties().Select(p => p.Name).ToList();

        Names(typeof(ScreenStatResponse)).Should().Equal(Names(typeof(ModuleScreenStatSummary)))
            .And.Equal("Field", "Label", "Unit", "PreviousField", "GoodWhen");
        Names(typeof(ModuleScreenSummary)).Last().Should().Be("Stats");
    }
}
