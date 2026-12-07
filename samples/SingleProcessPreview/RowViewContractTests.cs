using System.Net.Http;
using System.Text.Json;

namespace SingleProcessPreview;

// Validate the bytes returned by the running HTTP server, independent of the DTO definition.
// Values may contain these words in free text. Only JSON property names are restricted.
internal static class RowViewContractTests
{
    private static readonly HashSet<string> Forbidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "ec", "hsc", "au", "appleRawReason", "spd", "spdDiagnostic", "deviceModel", "deviceOsVersion",
        "deviceId", "proxyAddress", "srp", "srpMs", "srpElapsedMs", "businessCode", "stage"
    };

    private static readonly HashSet<string> RowFields = new(StringComparer.Ordinal)
    {
        "number", "account", "password", "outcome", "elapsedMs", "timeoutCount",
        "entrySwitchCount", "attemptCount", "deviceUsage", "reason"
    };
    private static readonly HashSet<string> UsageFields = new(StringComparer.Ordinal) { "used", "max" };

    private static bool ContainsForbiddenKey(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(property =>
            Forbidden.Contains(property.Name) || ContainsForbiddenKey(property.Value)),
        JsonValueKind.Array => element.EnumerateArray().Any(ContainsForbiddenKey),
        _ => false
    };

    private static bool ExactFields(JsonElement element, HashSet<string> fields)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
            if (!fields.Contains(field.Name) || !seen.Add(field.Name)) return false;
        return seen.Count == fields.Count;
    }

    private static bool ValidRow(JsonElement row)
    {
        if (!ExactFields(row, RowFields)) return false;
        var usage = row.GetProperty("deviceUsage");
        return ExactFields(usage, UsageFields) && usage.GetProperty("used").GetInt32() >= 1 &&
            usage.GetProperty("max").GetInt32() >= usage.GetProperty("used").GetInt32() &&
            row.GetProperty("number").GetInt32() > 0 && row.GetProperty("elapsedMs").GetInt64() >= 0 &&
            row.GetProperty("attemptCount").GetInt32() >= 1 && row.GetProperty("entrySwitchCount").GetInt32() >= 0 &&
            row.GetProperty("timeoutCount").GetInt32() >= 0 &&
            row.GetProperty("account").ValueKind == JsonValueKind.String && row.GetProperty("password").ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(row.GetProperty("outcome").GetString()) && !string.IsNullOrWhiteSpace(row.GetProperty("reason").GetString());
    }

    // Shared by auth, upload, controls, all result filters, capacity and summary HTTP tests.
    internal static async Task<string> ReadBodyAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        bool isState = response.IsSuccessStatusCode && response.RequestMessage!.RequestUri!.AbsolutePath.StartsWith("/task/state/", StringComparison.Ordinal);
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            if (isState) throw new DashboardWebTest.Failure(741);
            return body;
        }

        using var doc = JsonDocument.Parse(body);
        if (ContainsForbiddenKey(doc.RootElement)) throw new DashboardWebTest.Failure(740);
        if (isState && (!doc.RootElement.TryGetProperty("items", out var rows) || rows.ValueKind != JsonValueKind.Array ||
                !rows.EnumerateArray().All(ValidRow))) throw new DashboardWebTest.Failure(741);
        return body;
    }
}
