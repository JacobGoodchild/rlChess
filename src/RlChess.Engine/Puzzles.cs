namespace RlChess.Engine;

/// <summary>
/// A chess puzzle in lichess's format: the position <b>before</b> the opponent's last move, then the
/// moves in UCI. The first move is the opponent's (it sets the puzzle up); after that the solver and
/// the opponent take turns, so the solver plays moves 1, 3, 5, ... of <see cref="Moves"/>.
/// </summary>
public sealed record Puzzle(string Id, string Fen, IReadOnlyList<string> Moves, int Rating, IReadOnlyList<string> Themes)
{
    /// <summary>Extra words about where the puzzle came from (e.g. which bot missed it), or null.</summary>
    public string? Note { get; init; }

    /// <summary>Puzzles mined from your bots' games have no rating (0).</summary>
    public bool Rated => Rating > 0;

    /// <summary>The position the solver faces (after the opponent's setup move).</summary>
    public Position Start()
    {
        var p = Position.FromFen(Fen);
        p.MakeMove(Notation.ParseUci(p, Moves[0]));
        return p;
    }

    /// <summary>The side the solver plays.</summary>
    public Color Solver => Position.FromFen(Fen).SideToMove.Opponent();

    /// <summary>How many moves the solver has to find.</summary>
    public int SolverMoves => Moves.Count / 2;

    public string LichessUrl => $"https://lichess.org/training/{Id}";

    /// <summary>Reads one line of <c>puzzles.tsv</c>: id, FEN, moves, rating, themes (tab-separated).</summary>
    public static Puzzle? Parse(string line)
    {
        var p = line.Split('\t');
        if (p.Length < 4 || !int.TryParse(p[3], out var rating)) return null;
        var moves = p[2].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (moves.Length < 2) return null;
        var themes = p.Length > 4 ? p[4].Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
        return new Puzzle(p[0], p[1], moves, rating, themes) { Note = p.Length > 5 && p[5].Length > 0 ? p[5] : null };
    }

    public static List<Puzzle> ParseAll(string text) =>
        text.Split('\n').Select(l => Parse(l.TrimEnd('\r'))).OfType<Puzzle>().ToList();

    /// <summary>A friendlier name for a lichess theme tag ("mateIn2" → "Mate in 2").</summary>
    public static string ThemeName(string theme)
    {
        if (theme.StartsWith("mateIn") && theme.Length > 6) return $"Mate in {theme[6..]}";
        var words = new System.Text.StringBuilder();
        foreach (char c in theme)
        {
            if (char.IsUpper(c) && words.Length > 0) words.Append(' ');
            words.Append(words.Length == 0 ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c));
        }
        return words.ToString();
    }
}

/// <summary>
/// Steps through a puzzle as the solver plays: checks each move, plays the opponent's replies, and
/// says when it's solved or failed. A move that gives checkmate always counts as right, even if it
/// isn't the listed one (puzzles can have several mates); any other move must match the solution.
/// </summary>
public sealed class PuzzleAttempt
{
    public Puzzle Puzzle { get; }
    public Position Position { get; }
    /// <summary>Index into <see cref="Puzzle.Moves"/> of the next move to be played.</summary>
    public int Next { get; private set; } = 1;
    public bool Solved { get; private set; }
    public bool Failed { get; private set; }
    public bool Over => Solved || Failed;

    public PuzzleAttempt(Puzzle puzzle)
    {
        Puzzle = puzzle;
        Position = puzzle.Start();
    }

    /// <summary>The move the solver should play now (for hints and "show solution").</summary>
    public Move Expected => Notation.ParseUci(Position, Puzzle.Moves[Next]);

    public enum Verdict { Correct, Solved, Wrong }

    /// <summary>Would <paramref name="move"/> be accepted now? (The solution's move, or any checkmate.) Changes nothing.</summary>
    public bool IsRight(Move move)
    {
        if (Over) return false;
        if (move.ToUci() == Puzzle.Moves[Next]) return true;
        Position.MakeMove(move);
        bool mate = Position.IsCheckmate;
        Position.UndoMove();
        return mate;
    }

    /// <summary>
    /// The solver plays <paramref name="move"/>. If it's right, it is made on <see cref="Position"/> and the
    /// opponent's reply is returned (to animate), unless that was the last move. If wrong, the position is unchanged.
    /// </summary>
    public (Verdict Verdict, Move? Reply) Play(Move move)
    {
        if (Over) throw new InvalidOperationException("The puzzle is over.");
        if (!IsRight(move))
        {
            Failed = true;
            return (Verdict.Wrong, null);
        }
        Position.MakeMove(move);
        Next++;
        if (Next >= Puzzle.Moves.Count || Position.IsCheckmate)
        {
            Solved = true;
            return (Verdict.Solved, null);
        }
        var reply = Notation.ParseUci(Position, Puzzle.Moves[Next]);
        Position.MakeMove(reply);
        Next++;
        return (Verdict.Correct, reply);
    }

    /// <summary>Lets a computer player try the whole puzzle. True if it finds every move.</summary>
    public static bool Try(Puzzle puzzle, Players.IPlayer player)
    {
        var attempt = new PuzzleAttempt(puzzle);
        while (!attempt.Over)
        {
            var move = player.ChooseMove(attempt.Position.Clone());
            if (!attempt.Position.IsLegal(move)) return false;
            attempt.Play(move);
        }
        return attempt.Solved;
    }
}

/// <summary>
/// Puzzle ratings, like lichess's: solving a puzzle rated above you gains more than one rated below,
/// and the rating settles faster at first (bigger steps for the first puzzles).
/// </summary>
public static class PuzzleRating
{
    public const double Start = 1200;

    /// <summary>The new rating after an attempt. <paramref name="solved"/> counts only a clean solve (no hints).</summary>
    public static double Update(double rating, int puzzlesDone, int puzzleRating, bool solved)
    {
        double k = Math.Max(16, 64 - 2 * puzzlesDone); // 64 at first, settling to 16 after ~24 puzzles
        double expected = Ratings.Expected(rating - puzzleRating);
        return rating + k * ((solved ? 1 : 0) - expected);
    }

    /// <summary>
    /// A bot's puzzle rating from many attempts: the rating that best explains which puzzles it solved
    /// (maximum likelihood, treating each puzzle as an opponent of its rating), with a 95% margin.
    /// </summary>
    public static (double Rating, double Margin) Estimate(IReadOnlyList<(int PuzzleRating, bool Solved)> results)
    {
        if (results.Count == 0) return (Start, double.PositiveInfinity);
        const double scale = 400 / 2.302585092994046;
        // A small prior (one solve and one miss at the average puzzle rating) keeps it finite.
        double mean = results.Average(r => r.PuzzleRating);
        var all = results.Select(x => (Rating: x.PuzzleRating, Ok: x.Solved)).Append(((int)mean, true)).Append(((int)mean, false)).ToList();
        double r = mean;
        for (int iter = 0; iter < 200; iter++)
        {
            double gradient = 0, curvature = 0;
            foreach (var (pr, ok) in all)
            {
                double e = Ratings.Expected(r - pr);
                gradient += (ok ? 1 : 0) - e;
                curvature += e * (1 - e);
            }
            double step = Math.Clamp(scale * gradient / curvature, -300, 300);
            r += step;
            if (Math.Abs(step) < 1e-4) break;
        }
        double info = all.Sum(x => { double e = Ratings.Expected(r - x.Item1); return e * (1 - e); });
        return (r, 1.96 * scale / Math.Sqrt(info));
    }
}

/// <summary>
/// Finds puzzles in games: moments where the side to move had exactly one clearly winning move
/// (judged by an analysis engine) and didn't play it. Used to turn your bots' missed chances into
/// puzzles. The line is extended while the solver keeps having a single winning move (up to 3 moves).
/// </summary>
public static class PuzzleMiner
{
    /// <summary>One clearly winning move, and every other move much worse.</summary>
    public static bool IsUniqueWin(PositionEval e) =>
        e.BestMove is not null && e.Score.WinPercent >= 75 && e.SecondScore is { } second && second.WinPercent <= 55;

    /// <summary>
    /// Tries to make a puzzle at <paramref name="ply"/> of <paramref name="game"/> (the mover there is the
    /// one who should find the move). Returns null if there's no clear unique win, or the mover found it.
    /// </summary>
    public static async Task<Puzzle?> TryAt(Game game, int ply, IAnalysisEngine engine, AnalysisLimit limit, string note, CancellationToken ct = default)
    {
        if (ply < 1 || ply >= game.Moves.Count) return null;
        var position = game.PositionAt(ply);
        var eval = await engine.AnalyseAsync(position, limit with { Lines = 2 }, null, ct);
        if (!IsUniqueWin(eval) || eval.BestMove == game.Moves[ply]) return null;

        var before = game.PositionAt(ply - 1);
        var moves = new List<string> { game.Moves[ply - 1].ToUci(), eval.BestMove!.Value.ToUci() };
        var p = position.Clone();
        p.MakeMove(eval.BestMove.Value);
        for (int extra = 0; extra < 2 && !p.GetResult().IsOver; extra++)
        {
            var reply = await engine.AnalyseAsync(p, limit with { Lines = 1 }, null, ct);
            if (reply.BestMove is not { } r) break;
            var q = p.Clone();
            q.MakeMove(r);
            if (q.GetResult().IsOver) break;
            var next = await engine.AnalyseAsync(q, limit with { Lines = 2 }, null, ct);
            if (!IsUniqueWin(next)) break;
            moves.Add(r.ToUci());
            moves.Add(next.BestMove!.Value.ToUci());
            q.MakeMove(next.BestMove.Value);
            p = q;
        }
        var themes = new List<string> { "fromBotGame" };
        if (p.IsCheckmate) themes.Add("mate");
        string id = "b" + ((uint)HashCode.Combine(before.ToFen(), string.Join(' ', moves))).ToString("x8")[..6];
        return new Puzzle(id, before.ToFen(), moves, 0, themes) { Note = note };
    }

    /// <summary>A line of <c>bot-puzzles.tsv</c> (same columns as puzzles.tsv, plus the note).</summary>
    public static string ToTsv(Puzzle p) =>
        $"{p.Id}\t{p.Fen}\t{string.Join(' ', p.Moves)}\t{p.Rating}\t{string.Join(' ', p.Themes)}\t{p.Note}";
}
