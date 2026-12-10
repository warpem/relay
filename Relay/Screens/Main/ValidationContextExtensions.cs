using System.ComponentModel.DataAnnotations;

namespace Relay.Screens.Main;

public static class ValidationContextExtensions
{
    /// <summary>
    /// Attaches the error to the validated property. EditContext keeps a result without member names under the
    /// model itself, where editing a field never clears it, so the form would stay invalid after the field is fixed.
    /// </summary>
    public static ValidationResult Invalid(this ValidationContext context, string message) =>
        new(message, context.MemberName is { } member ? [member] : null);
}
