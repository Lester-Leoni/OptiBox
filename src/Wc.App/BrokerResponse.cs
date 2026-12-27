using System.Text.Json;
using Wc.Core.Elevation;

namespace Wc.App;

/// <summary>AUD-17: one guarded boundary for broker JSON. A malformed, truncated or
/// version-mismatched response becomes null instead of an unhandled JsonException/NRE
/// deep inside a UI handler.</summary>
internal static class BrokerResponse
{
    internal static T? Parse<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<T>(json, BrokerJson.Options); }
        catch (JsonException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (ArgumentException) { return null; }
    }

    internal static T? ParseAt<T>(BrokerResult result, int index) where T : class =>
        index >= 0 && index < result.AllResults.Count ? Parse<T>(result.AllResults[index]) : null;

    internal static T? ParseValue<T>(string? json) where T : struct
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<T>(json, BrokerJson.Options); }
        catch (JsonException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (ArgumentException) { return null; }
    }
}
