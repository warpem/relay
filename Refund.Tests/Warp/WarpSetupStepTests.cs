using System.Globalization;
using Refund.Components;
using Refund.Jobs.Fs.Warp;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Xunit;

namespace Refund.Tests.Warp;

/// <summary>
/// As with job parameters, a Setup field's step sets the precision it shows, so every default must fit it; and every
/// setting Setup shows exists in the settings.
/// </summary>
public class WarpSetupStepTests
{
    public static TheoryData<string> DecimalFields() => [.. WarpSetupCatalog.Fields.Where(f => f.Control == WarpSetupControl.Decimal).Select(f => f.Setting)];

    [Theory]
    [MemberData(nameof(DecimalFields))]
    public void DefaultFitsStepPrecision(string setting)
    {
        var field = WarpSetupCatalog.Field(setting)!;
        object? value = SettingPaths<WarpSettings>.Get(new WarpSettings(), setting);
        string step = field.Step.ToString(CultureInfo.InvariantCulture);
        int stepDigits = RobustFluentNumberField<decimal>.StepDecimals(step);
        Assert.True(RobustFluentNumberField<decimal>.Decimals(value) <= stepDigits,
            $"WarpSettings.{setting} defaults to {Convert.ToString(value, CultureInfo.InvariantCulture)} but its step {step} allows only {stepDigits} decimals");
    }

    [Fact]
    public void EverySettingIsOnAPage()
    {
        foreach (var field in WarpSetupCatalog.Fields) Assert.True(SettingPaths<WarpSettings>.Exists(field.Setting), field.Setting);
        // Every setting a change can name, so the changes bar and the rail can place it; the processing folder is the session's.
        foreach (var property in typeof(WarpSettings).GetProperties())
        {
            if (property.IsDefined(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), true) || property.Name == nameof(WarpSettings.OutputPath)) continue;
            if (property.PropertyType == typeof(WarpParticleBounds))
                foreach (var bound in typeof(WarpParticleBounds).GetProperties().Where(p => !p.IsDefined(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), true)))
                    Assert.NotNull(WarpSetupCatalog.Field($"{property.Name}.{bound.Name}"));
            else Assert.True(WarpSetupCatalog.Field(property.Name) != null, $"{property.Name} is on no Setup page");
        }
    }
}
