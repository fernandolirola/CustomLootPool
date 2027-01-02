using System.Globalization;
using MudBlazor;

namespace CustomLootPool.Web;

/// <summary>Accepts "2.5" and "2,5" on any Windows language. The default converter reads the other separator as a thousands mark (2.5 became 25)</summary>
internal static class DecimalInput
{
    internal static readonly IReversibleConverter<double, string?> Converter = Conversions.From<double, string?>(
        value => value.ToString("0.###", CultureInfo.CurrentCulture),
        text => string.IsNullOrWhiteSpace(text) ? 0 : TryParse(text, out double value) ? value : throw new FormatException());

    internal static bool TryParse(string? text, out double value) =>
        double.TryParse(text?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
