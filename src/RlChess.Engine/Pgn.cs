using System.Text;
using System.Text.RegularExpressions;

namespace RlChess.Engine;

/// <summary>A game read from PGN: its tags (White, Black, Event, ...) and the replayed game.</summary>
public sealed record PgnGame(IReadOnlyDictionary<string, string> Tags, Game Game)
{
    /// <summary>
    /// The clock after each half-move, from <c>{[%clk 0:02:51.3]}</c> comments (as chess.com and lichess write
    /// them): one entry per move, null where the PGN gave no clock. Empty if the PGN has no clocks at all.
    /// </summary>
    public IReadOnlyList<TimeSpan?> Clocks { get; init; } = [];
}

/// <summary>Reading PGN (the standard text format for chess games). Writing is <see cref="Game.ToPgn"/>.</summary>
public static partial class Pgn
{
    /// <summary>Reads the first game in <paramref name="text"/>.</summary>
    public static PgnGame Parse(string text) =>
        ParseAll(text).FirstOrDefault() ?? throw new FormatException("No game found in the PGN.");

    /// <summary>
    /// Reads every game in <paramref name="text"/> (e.g. a file saved by the Arena).
    /// Comments, variations and annotation symbols are skipped. Throws <see cref="FormatException"/>
    /// if a move is illegal or can't be understood.
    /// </summary>
    public static List<PgnGame> ParseAll(string text)
    {
        var games = new List<PgnGame>();
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var moveText = new StringBuilder();
        bool inBraceComment = false;

        void Flush()
        {
            if (tags.Count == 0 && string.IsNullOrWhiteSpace(moveText.ToString())) return;
            var game = BuildGame(tags, moveText.ToString(), out var clocks);
            games.Add(new PgnGame(new Dictionary<string, string>(tags), game) { Clocks = clocks });
            tags.Clear();
            moveText.Clear();
        }

        foreach (var rawLine in text.Replace("\r", "").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('%')) continue; // escape lines
            var tag = TagRegex().Match(line);
            if (tag.Success)
            {
                // A tag after some moves means a new game has started.
                if (moveText.ToString().Trim().Length > 0) Flush();
                tags[tag.Groups[1].Value] = tag.Groups[2].Value.Replace("\\\"", "\"").Replace("\\\\", "\\");
                continue;
            }
            moveText.Append(StripLineComment(line, ref inBraceComment)).Append(' ');
        }
        Flush();
        return games;
    }

    private static Game BuildGame(Dictionary<string, string> tags, string moveText, out List<TimeSpan?> clocks)
    {
        var game = new Game(tags.TryGetValue("FEN", out var fen) ? fen : null);
        string? resultToken = null;
        clocks = new List<TimeSpan?>();
        bool anyClock = false;

        foreach (var token in Tokenise(moveText))
        {
            if (token.StartsWith(ClockMarker, StringComparison.Ordinal))
            {
                // A clock comment belongs to the move just before it.
                if (game.Moves.Count > 0 && TimeSpan.TryParse(token[ClockMarker.Length..], System.Globalization.CultureInfo.InvariantCulture, out var left))
                {
                    while (clocks.Count < game.Moves.Count) clocks.Add(null);
                    clocks[game.Moves.Count - 1] = left;
                    anyClock = true;
                }
                continue;
            }
            if (token is "1-0" or "0-1" or "1/2-1/2" or "*") { resultToken = token; break; }
            if (game.IsOver) throw new FormatException($"Move '{token}' comes after the game has already ended.");
            if (!Notation.TryParseSan(game.Position, token, out var move) && !Notation.TryParseUci(game.Position, token, out move))
                throw new FormatException($"Illegal or unreadable move '{token}' after {game.Moves.Count} half-moves.");
            game.Play(move);
        }
        if (anyClock) while (clocks.Count < game.Moves.Count) clocks.Add(null);
        else clocks.Clear();

        // Respect a decisive/drawn result recorded in the PGN (e.g. resignation) if the rules didn't end it.
        resultToken ??= tags.GetValueOrDefault("Result");
        if (!game.IsOver && resultToken is "1-0" or "0-1" or "1/2-1/2")
        {
            var reason = ReasonFromTermination(tags.GetValueOrDefault("Termination", ""), draw: resultToken == "1/2-1/2");
            game.End(resultToken switch
            {
                "1-0" => GameResult.Win(Color.White, reason),
                "0-1" => GameResult.Win(Color.Black, reason),
                _ => GameResult.Draw(reason),
            });
        }
        return game;
    }

    /// <summary>
    /// Why a game ended early, from its Termination tag: our own texts (e.g. "Time out", "Draw agreed")
    /// and lichess's "Time forfeit". Otherwise resignation (decisive) or agreement (draw).
    /// </summary>
    private static GameEndReason ReasonFromTermination(string termination, bool draw)
    {
        termination = termination.Trim();
        foreach (var r in Enum.GetValues<GameEndReason>())
            if (r != GameEndReason.None && string.Equals(GameResult.Draw(r).ReasonText, termination, StringComparison.OrdinalIgnoreCase))
                return r;
        if (termination.Contains("move limit", StringComparison.OrdinalIgnoreCase)) return GameEndReason.MoveLimit;
        if (termination.Contains("time forfeit", StringComparison.OrdinalIgnoreCase)) return GameEndReason.Timeout;
        return draw ? GameEndReason.Agreement : GameEndReason.Resignation;
    }

    /// <summary>Cuts a ";" comment (runs to the end of the line), ignoring ";" inside {braces}.</summary>
    private static string StripLineComment(string line, ref bool inBrace)
    {
        for (int i = 0; i < line.Length; i++)
        {
            if (inBrace) { if (line[i] == '}') inBrace = false; }
            else if (line[i] == '{') inBrace = true;
            else if (line[i] == ';') return line[..i];
        }
        return line;
    }

    private static IEnumerable<string> Tokenise(string moveText)
    {
        // Drop {comments}, (variations, possibly nested) and $NAGs. ';' comments were removed per line.
        var sb = new StringBuilder();
        int depth = 0;
        for (int i = 0; i < moveText.Length; i++)
        {
            char c = moveText[i];
            if (c == '{')
            {
                int end = moveText.IndexOf('}', i + 1);
                string comment = end < 0 ? moveText[(i + 1)..] : moveText[(i + 1)..end];
                i = end < 0 ? moveText.Length : end;
                sb.Append(' ');
                // Keep the clock ("[%clk 0:02:51.3]") as a marker token; the rest of the comment is dropped.
                if (depth == 0 && ClockRegex().Match(comment) is { Success: true } clk) sb.Append(ClockMarker).Append(clk.Groups[1].Value).Append(' ');
            }
            else if (c == '(') depth++;
            else if (c == ')') { if (depth > 0) depth--; sb.Append(' '); }
            else if (depth == 0) sb.Append(c);
        }

        foreach (var part in sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith('$')) continue;
            // Strip leading move numbers like "12." or "12..." (possibly glued to the move: "12.Nf3").
            var token = MoveNumberRegex().Replace(part, "");
            if (token.Length == 0) continue;
            yield return token;
        }
    }

    [GeneratedRegex("^\\[\\s*(\\w+)\\s+\"(.*)\"\\s*\\]$")]
    private static partial Regex TagRegex();

    private const string ClockMarker = "\u0001clk=";

    [GeneratedRegex("\\[%clk\\s+(\\d+:\\d{1,2}:\\d{1,2}(?:\\.\\d+)?)\\]")]
    private static partial Regex ClockRegex();

    [GeneratedRegex("^\\d+\\.+")]
    private static partial Regex MoveNumberRegex();
}
