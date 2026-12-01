using System.Text;
using System.Text.Json;

namespace RlChess.Players;

/// <summary>
/// Every run of the Arena's <c>ratings</c> command, so the website can chart your bots' ratings over
/// time (<c>src/RlChess.Web/wwwroot/ratings-history.json</c>). Runs on different scales (Random = 200 vs
/// anchored to Stockfish) shouldn't be compared, so each run remembers its scale.
/// </summary>
public sealed class RatingsHistory
{
    public sealed record Run(DateTime When, bool EngineScale, string Anchor, int GamesPerPairing, List<RatingsFile.Row> Players);

    public List<Run> Runs { get; init; } = new();

    public void Add(RatingsFile file, DateTime when) =>
        Runs.Add(new Run(when, file.EngineScale, file.Anchor, file.GamesPerPairing, file.Players));

    /// <summary>The previous run on the same scale as <paramref name="engineScale"/>, if any.</summary>
    public Run? LastOnScale(bool engineScale) => Runs.LastOrDefault(r => r.EngineScale == engineScale);

    public string ToJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteStartArray("runs");
            foreach (var run in Runs)
            {
                w.WriteStartObject();
                w.WriteString("when", run.When.ToString("yyyy-MM-ddTHH:mm"));
                w.WriteBoolean("engineScale", run.EngineScale);
                w.WriteString("anchor", run.Anchor);
                w.WriteNumber("gamesPerPairing", run.GamesPerPairing);
                w.WriteStartArray("players");
                foreach (var r in run.Players)
                {
                    w.WriteStartObject();
                    w.WriteString("spec", r.Spec);
                    w.WriteString("name", r.Name);
                    w.WriteNumber("rating", Math.Round(r.Rating));
                    w.WriteNumber("margin", double.IsFinite(r.Margin) ? Math.Round(r.Margin) : -1);
                    w.WriteNumber("games", r.Games);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray()) + "\n";
    }

    public static RatingsHistory Parse(string? json)
    {
        var h = new RatingsHistory();
        if (string.IsNullOrWhiteSpace(json)) return h;
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var run in doc.RootElement.GetProperty("runs").EnumerateArray())
            {
                var rows = run.GetProperty("players").EnumerateArray().Select(p => new RatingsFile.Row(
                    p.GetProperty("spec").GetString() ?? "", p.GetProperty("name").GetString() ?? "",
                    p.GetProperty("rating").GetDouble(), p.GetProperty("margin").GetDouble(),
                    p.TryGetProperty("games", out var g) ? g.GetInt32() : 0, 0)).ToList();
                h.Runs.Add(new Run(
                    DateTime.TryParse(run.GetProperty("when").GetString(), out var d) ? d : DateTime.MinValue,
                    run.TryGetProperty("engineScale", out var es) && es.ValueKind == JsonValueKind.True,
                    run.TryGetProperty("anchor", out var a) ? a.GetString() ?? "" : "",
                    run.TryGetProperty("gamesPerPairing", out var gp) ? gp.GetInt32() : 0,
                    rows));
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { }
        return h;
    }
}
