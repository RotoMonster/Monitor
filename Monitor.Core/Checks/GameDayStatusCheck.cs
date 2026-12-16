using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Monitor.Core.Checks;

public class GameDayStatusCheck : MonitorCheck
{
    private const string AiPrompt =
        "Search the web for the official NFL game-day inactives list for the {away} at {home} game (kickoff {kickoff} ET). " +
        "Teams announce inactives about 90 minutes before kickoff. List every inactive player for both teams. " +
        "Return JSON only: {\"published\": true or false, \"inactives\": [{\"name\": \"\", \"team\": \"\", \"position\": \"\"}], \"source\": \"\"}. " +
        "If the inactives have not been announced yet, return published false and an empty list. Do not guess.";

    private static readonly Regex NameField = new(@"\\?""name\\?""\s*:\s*\\?""([^""\\]+)\\?""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PublishedField = new(@"\\?""published\\?""\s*:\s*(true|false)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly InjuryImportSettings _import;
    private readonly GameDayStatusSettings _settings;
    private readonly ReturnDateSettings _ai;
    private readonly HttpClient _http;
    private readonly HashSet<string> _aiDone = new();

    public GameDayStatusCheck(InjuryImportSettings import, GameDayStatusSettings settings, ReturnDateSettings ai)
    {
        _import = import;
        _settings = settings;
        _ai = ai;
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        Interval = TimeSpan.FromMinutes(Math.Max(1, settings.IntervalMinutes));
    }

    public override string Name => "Game day Active/Inactive (Gemini)";

    public override string Category => "Injuries";

    protected override async Task<CheckResult> ExecuteAsync(CancellationToken ct)
    {
        var url = _import.BaseUrl.TrimEnd('/') + "/api/injuries/gameday?windowMinutes=" + Math.Max(1, _settings.WindowMinutes);

        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("X-API-Key", _import.ApiKey);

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

            int active = 0, inactive = 0, cleared = 0;
            if (root.TryGetProperty("result", out var r))
            {
                active = Int(r, "active");
                inactive = Int(r, "inactive");
                cleared = Int(r, "cleared");
            }

            var games = root.TryGetProperty("games", out var g) && g.ValueKind == JsonValueKind.Array ? g.EnumerateArray().ToList() : new List<JsonElement>();
            if (games.Count == 0)
                return Ok(cleared > 0 ? $"No games starting soon, cleared {cleared} old status(es)." : "No games starting soon.");

            var details = new StringBuilder();
            if (_settings.AiCompare && !string.IsNullOrWhiteSpace(_ai.ApiKey))
            {
                foreach (var game in games)
                    foreach (var setup in _settings.AiApiSourceSetupIds)
                        await CompareAsync(game, setup, details, ct);
            }

            details.AppendLine(body);
            return Ok($"{games.Count} game(s): {active} active, {inactive} inactive.", details.ToString());
        }
        catch (JsonException)
        {
            return Failed("Could not read the response.", body);
        }
    }

    private async Task CompareAsync(JsonElement game, int setup, StringBuilder details, CancellationToken ct)
    {
        var id = Int(game, "id");
        var doneKey = id + "-" + setup;
        if (id == 0 || _aiDone.Contains(doneKey)) return;
        if (!game.TryGetProperty("kickoffUtc", out var k) || !k.TryGetDateTime(out var kickoff)) return;

        var minutes = (kickoff.ToUniversalTime() - DateTime.UtcNow).TotalMinutes;
        if (minutes > _settings.AiMinutesBefore || minutes < -20) return;

        var name = Str(game, "name") + " [" + (setup == 1 ? "Grok" : setup == 3 ? "Gemini" : "AI " + setup) + "]";
        var sleeper = game.TryGetProperty("sleeperOut", out var so) && so.ValueKind == JsonValueKind.Array
            ? so.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
            : new List<string>();

        var url = _ai.BaseUrl.TrimEnd('/') + "/api/AIResponse/GenerateAIResponseByQueryTextValue"
                  + "?queryText=" + Uri.EscapeDataString(AiPrompt)
                  + "&apiSourceSetupId=" + setup.ToString(CultureInfo.InvariantCulture);

        string aiBody;
        var started = DateTime.UtcNow;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(new Dictionary<string, string>
                {
                    ["away"] = Str(game, "away"),
                    ["home"] = Str(game, "home"),
                    ["kickoff"] = Str(game, "kickoffEastern")
                })
            };
            request.Headers.Add("X-API-Key", _ai.ApiKey);
            using var response = await _http.SendAsync(request, ct);
            aiBody = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                Log($"{name} | AI HTTP {(int)response.StatusCode} | {aiBody}");
                details.AppendLine($"{name}: AI returned {(int)response.StatusCode}");
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"{name} | AI error {ex.Message}");
            details.AppendLine($"{name}: AI error {ex.Message}");
            return;
        }

        var seconds = (DateTime.UtcNow - started).TotalSeconds;
        var published = PublishedField.Match(aiBody) is { Success: true } pm && pm.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
        var aiNames = NameField.Matches(aiBody).Select(m => m.Groups[1].Value.Trim()).Where(x => x.Length > 0).Distinct().ToList();

        if (!published)
        {
            Log($"{name} | {minutes:0} min before | AI says not published yet | {seconds:0}s");
            details.AppendLine($"{name}: AI says inactives not published yet ({minutes:0} min before kickoff)");
            return;
        }

        _aiDone.Add(doneKey);

        var sleeperKeys = sleeper.GroupBy(s => Key(s.Split(" (")[0])).ToDictionary(x => x.Key, x => x.First());
        var aiKeys = aiNames.GroupBy(n => Key(n)).ToDictionary(x => x.Key, x => x.First());
        var both = sleeperKeys.Keys.Where(aiKeys.ContainsKey).Select(x => sleeperKeys[x]).ToList();
        var onlySleeper = sleeperKeys.Keys.Where(x => !aiKeys.ContainsKey(x)).Select(x => sleeperKeys[x]).ToList();

        var line = $"{name} | {minutes:0} min before | {seconds:0}s | AI listed {aiNames.Count} | Sleeper skill-position Out {sleeper.Count} | both {both.Count} | Sleeper only: {string.Join(", ", onlySleeper)} | AI list: {string.Join(", ", aiNames)}";
        Log(line);
        Log($"{name} | raw AI: {aiBody}");
        details.AppendLine(line);
    }

    private static string Key(string name)
    {
        var s = Regex.Replace((name ?? "").ToLowerInvariant(), @"\b(jr|sr|ii|iii|iv)\b", "");
        return Regex.Replace(s, "[^a-z]", "");
    }

    private static void Log(string line)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RotoMonsterMonitor");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "gameday-ai.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " | " + line + Environment.NewLine);
        }
        catch
        {
        }
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int Int(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
}
