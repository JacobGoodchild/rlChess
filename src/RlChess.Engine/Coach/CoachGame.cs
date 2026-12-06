using System.Globalization;
using System.Text.Json;

namespace RlChess.Engine.Coach;

public enum TimeClass { Bullet, Blitz, Rapid, Daily }

/// <summary>One of the player's games, as fetched from chess.com (or read from an uploaded PGN) and stored.</summary>
public sealed record CoachGameInfo
{
    public required string Id { get; init; }
    public string Url { get; init; } = "";
    public DateTime EndUtc { get; init; }
    public TimeClass TimeClass { get; init; }
    /// <summary>chess.com's form: "180+2" (seconds + increment), "60", "1/86400" for daily.</summary>
    public string TimeControl { get; init; } = "";
    public Color Me { get; init; }
    public string Opponent { get; init; } = "";
    public int MyRating { get; init; }
    public int OpponentRating { get; init; }
    /// <summary>1 win, 0.5 draw, 0 loss (for the player).</summary>
    public double Score { get; init; }
    /// <summary>The player lost on time.</summary>
    public bool LostOnTime { get; init; }
    public required string Pgn { get; init; }

    /// <summary>Starting time and increment, if the game had a clock (not daily).</summary>
    public (TimeSpan Start, TimeSpan Increment)? Clock
    {
        get
        {
            if (TimeControl.Contains('/')) return null;
            var parts = TimeControl.Split('+');
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var start)) return null;
            double inc = parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var i) ? i : 0;
            return (TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(inc));
        }
    }

    /// <summary>"3+0", "10+5", "1 min".</summary>
    public string TimeControlText
    {
        get
        {
            if (Clock is not { } c) return "daily";
            var min = c.Start.TotalMinutes;
            string m = min >= 1 ? min.ToString("0.#", CultureInfo.InvariantCulture) : $"{c.Start.TotalSeconds:0}s";
            return $"{m}+{c.Increment.TotalSeconds:0}";
        }
    }

    /// <summary>chess.com's rule for the time class: estimated game length = start + 40 × increment.</summary>
    public static TimeClass ClassFor(string timeControl)
    {
        if (timeControl.Contains('/')) return TimeClass.Daily;
        var parts = timeControl.Split('+');
        double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var start);
        double inc = parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var i) ? i : 0;
        double est = start + 40 * inc;
        return est < 180 ? TimeClass.Bullet : est < 600 ? TimeClass.Blitz : TimeClass.Rapid;
    }

    // ------------------------------------------------------------------ storage (one JSON object per game)

    public string ToJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("id", Id);
            w.WriteString("url", Url);
            w.WriteNumber("end", new DateTimeOffset(DateTime.SpecifyKind(EndUtc, DateTimeKind.Utc)).ToUnixTimeSeconds());
            w.WriteString("class", TimeClass.ToString().ToLowerInvariant());
            w.WriteString("tc", TimeControl);
            w.WriteString("me", Me == Color.White ? "w" : "b");
            w.WriteString("opp", Opponent);
            w.WriteNumber("myRating", MyRating);
            w.WriteNumber("oppRating", OpponentRating);
            w.WriteNumber("score", Score);
            w.WriteBoolean("lostOnTime", LostOnTime);
            w.WriteString("pgn", Pgn);
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    public static CoachGameInfo FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        return new CoachGameInfo
        {
            Id = S("id"), Url = S("url"),
            EndUtc = DateTimeOffset.FromUnixTimeSeconds(r.GetProperty("end").GetInt64()).UtcDateTime,
            TimeClass = Enum.TryParse<TimeClass>(S("class"), true, out var tc) ? tc : TimeClass.Blitz,
            TimeControl = S("tc"), Me = S("me") == "b" ? Color.Black : Color.White, Opponent = S("opp"),
            MyRating = r.GetProperty("myRating").GetInt32(), OpponentRating = r.GetProperty("oppRating").GetInt32(),
            Score = r.GetProperty("score").GetDouble(), LostOnTime = r.GetProperty("lostOnTime").GetBoolean(), Pgn = S("pgn"),
        };
    }
}

/// <summary>Reads chess.com's public API answers (https://api.chess.com/pub/player/{user}/games/...).</summary>
public static class ChessCom
{
    private static readonly HashSet<string> DrawCodes = ["agreed", "repetition", "stalemate", "insufficient", "50move", "timevsinsufficient"];

    /// <summary>The monthly archive URLs from <c>/games/archives</c>, newest first.</summary>
    public static List<string> ParseArchives(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = doc.RootElement.GetProperty("archives").EnumerateArray().Select(a => a.GetString() ?? "").Where(a => a.Length > 0).ToList();
        list.Reverse();
        return list;
    }

    /// <summary>Standard-chess games from one month's JSON, from <paramref name="username"/>'s side. Others (variants, unreadable) are skipped.</summary>
    public static List<CoachGameInfo> ParseMonth(string json, string username)
    {
        var games = new List<CoachGameInfo>();
        using var doc = JsonDocument.Parse(json);
        foreach (var g in doc.RootElement.GetProperty("games").EnumerateArray())
        {
            try
            {
                string S(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                if (S(g, "rules") != "chess") continue;
                string pgn = S(g, "pgn");
                if (pgn.Length == 0) continue;
                var white = g.GetProperty("white");
                var black = g.GetProperty("black");
                bool meWhite = string.Equals(S(white, "username"), username, StringComparison.OrdinalIgnoreCase);
                bool meBlack = string.Equals(S(black, "username"), username, StringComparison.OrdinalIgnoreCase);
                if (!meWhite && !meBlack) continue;
                var mine = meWhite ? white : black;
                var theirs = meWhite ? black : white;
                string result = S(mine, "result");
                string tc = S(g, "time_control");
                string tclass = S(g, "time_class");
                games.Add(new CoachGameInfo
                {
                    Id = S(g, "uuid") is { Length: > 0 } uuid ? uuid : S(g, "url"),
                    Url = S(g, "url"),
                    EndUtc = DateTimeOffset.FromUnixTimeSeconds(g.GetProperty("end_time").GetInt64()).UtcDateTime,
                    TimeClass = Enum.TryParse<TimeClass>(tclass, true, out var c) ? c : CoachGameInfo.ClassFor(tc),
                    TimeControl = tc,
                    Me = meWhite ? Color.White : Color.Black,
                    Opponent = S(theirs, "username"),
                    MyRating = mine.TryGetProperty("rating", out var mr) ? mr.GetInt32() : 0,
                    OpponentRating = theirs.TryGetProperty("rating", out var tr) ? tr.GetInt32() : 0,
                    Score = result == "win" ? 1 : DrawCodes.Contains(result) ? 0.5 : 0,
                    LostOnTime = result == "timeout",
                    Pgn = pgn,
                });
            }
            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
            {
                // One odd game shouldn't stop the rest.
            }
        }
        return games;
    }

    /// <summary>
    /// Games from an exported PGN file (chess.com's "Download" or lichess's export), from <paramref name="username"/>'s side.
    /// Used when the API can't be reached.
    /// </summary>
    public static List<CoachGameInfo> FromPgnFile(string text, string username)
    {
        var games = new List<CoachGameInfo>();
        foreach (var chunk in SplitGames(text))
        {
            PgnGame parsed;
            try { parsed = Pgn.Parse(chunk); } catch (FormatException) { continue; }
            var t = parsed.Tags;
            bool meWhite = string.Equals(t.GetValueOrDefault("White"), username, StringComparison.OrdinalIgnoreCase);
            bool meBlack = string.Equals(t.GetValueOrDefault("Black"), username, StringComparison.OrdinalIgnoreCase);
            if (!meWhite && !meBlack) continue;
            if (t.TryGetValue("Variant", out var variant) && !variant.Equals("Standard", StringComparison.OrdinalIgnoreCase)) continue;
            string res = t.GetValueOrDefault("Result", "*");
            double score = res == "1/2-1/2" ? 0.5 : (res == "1-0") == meWhite && res != "*" ? 1 : 0;
            string tc = t.GetValueOrDefault("TimeControl", "");
            string date = t.GetValueOrDefault("UTCDate", t.GetValueOrDefault("EndDate", t.GetValueOrDefault("Date", "")));
            string time = t.GetValueOrDefault("UTCTime", t.GetValueOrDefault("EndTime", "00:00:00"));
            DateTime.TryParseExact($"{date} {time}".Trim(), ["yyyy.MM.dd HH:mm:ss", "yyyy.MM.dd"], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var end);
            string opp = meWhite ? t.GetValueOrDefault("Black", "?") : t.GetValueOrDefault("White", "?");
            int.TryParse(t.GetValueOrDefault(meWhite ? "WhiteElo" : "BlackElo"), out var myElo);
            int.TryParse(t.GetValueOrDefault(meWhite ? "BlackElo" : "WhiteElo"), out var oppElo);
            string link = t.GetValueOrDefault("Link", t.GetValueOrDefault("Site", ""));
            games.Add(new CoachGameInfo
            {
                Id = link.StartsWith("http") ? link : "pgn-" + ((uint)chunk.GetHashCode()).ToString("x8"),
                Url = link.StartsWith("http") ? link : "",
                EndUtc = end, TimeClass = CoachGameInfo.ClassFor(tc), TimeControl = tc,
                Me = meWhite ? Color.White : Color.Black, Opponent = opp, MyRating = myElo, OpponentRating = oppElo,
                Score = score,
                LostOnTime = score == 0 && t.GetValueOrDefault("Termination", "").Contains("time", StringComparison.OrdinalIgnoreCase),
                Pgn = chunk,
            });
        }
        return games;
    }

    /// <summary>Splits a multi-game PGN file into one text per game (a tag line after move text starts a new game).</summary>
    /// <summary>The player who appears in most games of a PGN file (whose games it presumably is), or null if none.</summary>
    public static string? MostCommonPlayer(string text)
    {
        var tag = new System.Text.RegularExpressions.Regex(@"^\[(White|Black) ""([^""]+)""\]", System.Text.RegularExpressions.RegexOptions.Multiline);
        return tag.Matches(text).Select(m => m.Groups[2].Value.Trim()).Where(n => n.Length > 0 && n != "?")
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
    }

    public static IEnumerable<string> SplitGames(string text)
    {
        var sb = new System.Text.StringBuilder();
        bool inMoves = false;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && inMoves)
            {
                yield return sb.ToString();
                sb.Clear();
                inMoves = false;
            }
            if (line.Length > 0 && !line.StartsWith('[')) inMoves = true;
            sb.Append(raw).Append('\n');
        }
        if (sb.ToString().Trim().Length > 0) yield return sb.ToString();
    }
}
