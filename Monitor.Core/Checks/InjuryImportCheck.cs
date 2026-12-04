using System.Text.Json;

namespace Monitor.Core.Checks;

public class InjuryImportCheck : MonitorCheck
{
    private readonly InjuryImportSettings _settings;
    private readonly HttpClient _http;

    public InjuryImportCheck(InjuryImportSettings settings)
    {
        _settings = settings;
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(Math.Max(1, settings.TimeoutMinutes))
        };
        Interval = TimeSpan.FromMinutes(Math.Max(1, settings.IntervalMinutes));
    }

    public override string Name => "Injury import (" + _settings.Provider.Trim().ToUpperInvariant() + ")";

    public override string Category => "Injuries";

    protected override async Task<CheckResult> ExecuteAsync(CancellationToken ct)
    {
        var url = _settings.BaseUrl.TrimEnd('/') + "/api/injuries/" + _settings.Provider.Trim().ToLowerInvariant();

        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("X-API-Key", _settings.ApiKey);

        var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
            return Failed($"Returned {(int)response.StatusCode}.", body);

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("skipped", out var skipped))
                return Ok("Skipped: " + skipped.GetString());

            var matched = Int(root, "matched");
            var unmatched = Int(root, "unmatched");
            int added = 0, updated = 0, removed = 0, statusesAdded = 0, statusesOff = 0;

            if (root.TryGetProperty("imported", out var imported))
            {
                added = Int(imported, "added");
                updated = Int(imported, "updated");
                removed = Int(imported, "removed");
            }

            if (root.TryGetProperty("resolved", out var resolved))
            {
                statusesAdded = Int(resolved, "statusesAdded");
                statusesOff = Int(resolved, "statusesDeactivated");
            }

            var details = $"matched {matched}, unmatched {unmatched}\ninjuries +{added} ~{updated} -{removed}\nstatuses +{statusesAdded} -{statusesOff}";

            if (matched == 0)
                return Attention("No injured players matched.", details);

            return Ok($"{matched} matched, {added + updated + removed} injury change(s), {statusesAdded} new status(es).", details);
        }
        catch (JsonException)
        {
            return Failed("Could not read the response.", body);
        }
    }

    private static int Int(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
}
