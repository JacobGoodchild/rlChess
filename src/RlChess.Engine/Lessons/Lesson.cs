using System.Text.Json;

namespace RlChess.Engine.Lessons;

/// <summary>What a lesson step does.</summary>
public enum StepKind
{
    /// <summary>A few sentences about a position, with arrows and highlighted squares.</summary>
    Explain,
    /// <summary>A short sequence played on the board, one move at a time (forward / back).</summary>
    Show,
    /// <summary>The learner finds the move (or a short line: their moves, with the opponent's replies played for them).</summary>
    Try,
    /// <summary>The one rule to remember.</summary>
    Recap,
}

/// <summary>An arrow on the board, e.g. "e2e4" (green), "e2e4r" (red), "e2e4b" (blue), "e2e4y" (yellow).</summary>
public readonly record struct Arrow(int From, int To, char Colour)
{
    public static bool TryParse(string s, out Arrow arrow)
    {
        arrow = default;
        if (s.Length is not (4 or 5)) return false;
        int from = Square.Parse(s.AsSpan(0, 2)), to = Square.Parse(s.AsSpan(2, 2));
        char c = s.Length == 5 ? s[4] : 'g';
        if (from < 0 || to < 0 || from == to || "grby".IndexOf(c) < 0) return false;
        arrow = new Arrow(from, to, c);
        return true;
    }
}

/// <summary>One step of a lesson. Positions are FEN; moves are SAN (as a person would write them).</summary>
public sealed class LessonStep
{
    public StepKind Kind { get; init; }
    /// <summary>The position. Null: carry on from where the previous step ended.</summary>
    public string? Fen { get; init; }
    public string Text { get; init; } = "";
    /// <summary>Show: the moves to play. Try: the solution line (learner, reply, learner, …).</summary>
    public IReadOnlyList<string> Moves { get; init; } = [];
    /// <summary>Show: a sentence for each move (optional, same length as <see cref="Moves"/>; "" for none).</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
    /// <summary>Try: other first moves that are just as good (each one checked by the content checker).</summary>
    public IReadOnlyList<string> Accept { get; init; } = [];
    public IReadOnlyList<string> Arrows { get; init; } = [];
    /// <summary>Squares to highlight, e.g. "e4". A "!" suffix marks a danger square (red).</summary>
    public IReadOnlyList<string> Marks { get; init; } = [];
    /// <summary>Try: shown after the second wrong move.</summary>
    public string? Hint { get; init; }
    /// <summary>Try: said when the learner finds it (why it works).</summary>
    public string? Why { get; init; }
    /// <summary>The line ends in checkmate (the checker makes sure it does).</summary>
    public bool Mate { get; init; }
    /// <summary>"white" or "black": which way up the board is (default: the side to move).</summary>
    public string? Orient { get; init; }
}

/// <summary>A lesson: its tile (title, hook, band) and its steps.</summary>
public sealed class Lesson
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Hook { get; init; } = "";
    /// <summary>0 = beginner (0–500), 1 = 500–1000, 2 = 1000–1500, 3 = 1500–2000, 4 = 2000+.</summary>
    public int Band { get; init; }
    /// <summary>Coach mistake ids this lesson teaches about (e.g. "hung-piece", "fork-against").</summary>
    public IReadOnlyList<string> Leaks { get; init; } = [];
    /// <summary>Lichess puzzle themes for the exercises (e.g. "fork").</summary>
    public IReadOnlyList<string> Themes { get; init; } = [];
    /// <summary>A small piece letter for the tile picture (K, Q, R, B, N, P).</summary>
    public string Icon { get; init; } = "P";
    public int Minutes { get; init; } = 5;
    public IReadOnlyList<LessonStep> Steps { get; init; } = [];

    public static readonly string[] BandNames = ["Beginner", "Improver", "Club player", "Strong club", "Expert"];
    public static readonly string[] BandRanges = ["0–500", "500–1000", "1000–1500", "1500–2000", "2000+"];
    /// <summary>Puzzle ratings used for each band's exercises.</summary>
    public static readonly (int Low, int High)[] BandRatings = [(400, 800), (600, 1100), (1000, 1550), (1450, 2000), (1900, 2600)];

    public static int BandOf(int rating) => rating < 500 ? 0 : rating < 1000 ? 1 : rating < 1500 ? 2 : rating < 2000 ? 3 : 4;

    /// <summary>Reads a lesson file (see wwwroot/lessons). Throws <see cref="FormatException"/> on bad data.</summary>
    public static Lesson Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return FromJson(doc.RootElement);
        }
        catch (JsonException e) { throw new FormatException(e.Message, e); }
    }

    /// <summary>Reads the index: every lesson's tile, without steps.</summary>
    public static List<Lesson> ParseIndex(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return doc.RootElement.EnumerateArray().Select(FromJson).ToList();
        }
        catch (JsonException e) { throw new FormatException(e.Message, e); }
    }

    private static Lesson FromJson(JsonElement e) => new()
    {
        Id = Str(e, "id") ?? throw new FormatException("A lesson has no id."),
        Title = Str(e, "title") ?? "",
        Hook = Str(e, "hook") ?? "",
        Band = e.TryGetProperty("band", out var b) ? b.GetInt32() : 0,
        Leaks = List(e, "leaks"),
        Themes = List(e, "themes"),
        Icon = Str(e, "icon") ?? "P",
        Minutes = e.TryGetProperty("minutes", out var m) ? m.GetInt32() : 5,
        Steps = e.TryGetProperty("steps", out var s) ? s.EnumerateArray().Select(StepFrom).ToList() : [],
    };

    private static LessonStep StepFrom(JsonElement e) => new()
    {
        Kind = (Str(e, "kind") ?? "explain") switch
        {
            "explain" => StepKind.Explain, "show" => StepKind.Show, "try" => StepKind.Try, "recap" => StepKind.Recap,
            var k => throw new FormatException($"Unknown step kind '{k}'."),
        },
        Fen = Str(e, "fen"),
        Text = Str(e, "text") ?? "",
        Moves = List(e, "moves"),
        Notes = List(e, "notes"),
        Accept = List(e, "accept"),
        Arrows = List(e, "arrows"),
        Marks = List(e, "marks"),
        Hint = Str(e, "hint"),
        Why = Str(e, "why"),
        Mate = e.TryGetProperty("mate", out var mt) && mt.GetBoolean(),
        Orient = Str(e, "orient"),
    };

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IReadOnlyList<string> List(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return [];
        if (v.ValueKind == JsonValueKind.String) return v.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return v.EnumerateArray().Select(x => x.GetString() ?? "").ToList();
    }

    /// <summary>The position each step starts from (a step without a FEN carries on from the end of the one before).</summary>
    public List<Position> StartPositions()
    {
        var list = new List<Position>();
        Position? current = null;
        foreach (var s in Steps)
        {
            if (s.Fen is { } fen)
            {
                try { current = Position.FromFen(fen); }
                catch (FormatException) { current = new Position(); } // reported by LessonCheck
            }
            current ??= new Position();
            list.Add(current.Clone());
            if (s.Kind is StepKind.Show or StepKind.Try)
            {
                var p = current.Clone();
                foreach (var san in s.Moves)
                {
                    if (!Notation.TryParseSan(p, san, out var mv)) break;
                    p.MakeMove(mv);
                }
                current = p;
            }
        }
        return list;
    }
}
