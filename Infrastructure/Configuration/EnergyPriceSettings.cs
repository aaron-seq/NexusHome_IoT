using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace NexusHome.IoT.Infrastructure.Configuration;

/// <summary>
/// What a kilowatt-hour costs. Reports multiply the stored energy by it, or have no costs without it.
/// </summary>
public class EnergyPriceSettings : IValidatableObject
{
    // As fractions, because a range of whole numbers rounds the price before it compares.
    [Range(0.0, 1_000_000.0, ErrorMessage = "EnergyPrice__PerKwh must be 0 to 1000000.")]
    public decimal? PerKwh { get; set; }

    /// <summary>
    /// ISO 4217 code such as EUR, in any case
    /// </summary>
    public string? Currency { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        // Compose passes on an empty value for a setting that is not set.
        if (PerKwh == null != string.IsNullOrEmpty(Currency))
        {
            yield return new ValidationResult("Set both EnergyPrice__PerKwh and EnergyPrice__Currency, or neither.");
        }
        else if (PerKwh != null && !CultureInfo.GetCultures(CultureTypes.SpecificCultures)
            .Any(culture => new RegionInfo(culture.Name).ISOCurrencySymbol.Equals(Currency, StringComparison.OrdinalIgnoreCase)))
        {
            yield return new ValidationResult($"EnergyPrice__Currency must be the code of a currency, such as EUR, not '{Currency}'.");
        }
    }
}
