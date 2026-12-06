using System.Text;

namespace RlChess.Engine.Coach;

/// <summary>
/// Stockfish's work on one game, as stored: a quick verdict on every position, and a deeper one
/// (two best lines, with the full line) on the positions around the player's possible mistakes.
/// The detectors run on this each time the report is built, so improving a detector needs no re-analysis.
/// </summary>
public sealed class GameAnalysis
{
    /// <summary>Bump when the stored eval format or the analysis budget changes in a way that needs re-analysis.</summary>
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;
    /// <summary>One per position (start first); null until analysed.</summary>
    public List<PositionEval?> Quick { get; init; } = new();
    /// <summary>Deeper verdicts by ply (position index).</summary>
    public Dictionary<int, PositionEval> Deep { get; init; } = new();
    /// <summary>Both passes finished.</summary>
    public bool Done { get; set; }

    /// <summary>The best verdict we have for a position.</summary>
    public PositionEval? At(int ply) => Deep.TryGetValue(ply, out var d) ? d : ply < Quick.Count ? Quick[ply] : null;

    // ------------------------------------------------------------------ storage

    /// <summary>
    /// Compact text: <c>v1|done|quick|deep</c>. Quick is one entry per position separated by ';'; deep is
    /// <c>ply=entry</c> separated by '/'. An entry is <c>score,best,second,secondMove,line</c> with scores as
    /// "c31" (centipawns) or "m-2" (mate), moves in UCI and the line space-separated. Empty fields are allowed.
    /// </summary>
    public string Encode()
    {
        var sb = new StringBuilder();
        sb.Append('v').Append(Version).Append('|').Append(Done ? '1' : '0').Append('|');
        sb.Append(string.Join(';', Quick.Select(e => e is null ? "" : EncodeEval(e))));
        sb.Append('|');
        sb.Append(string.Join('/', Deep.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={EncodeEval(kv.Value)}")));
        return sb.ToString();
    }

    /// <summary>Reads <see cref="Encode"/>'s text back for <paramref name="game"/>. Null if it's from another format version or unreadable.</summary>
    public static GameAnalysis? Decode(string text, Game game)
    {
        var parts = text.Split('|');
        if (parts.Length != 4 || parts[0] != $"v{CurrentVersion}") return null;
        try
        {
            var positions = new List<Position>();
            var p = Position.FromFen(game.StartFen);
            positions.Add(p.Clone());
            foreach (var m in game.Moves) { p.MakeMove(m); positions.Add(p.Clone()); }

            var a = new GameAnalysis { Done = parts[1] == "1" };
            if (parts[2].Length > 0)
            {
                var entries = parts[2].Split(';');
                for (int i = 0; i < entries.Length && i < positions.Count; i++)
                    a.Quick.Add(entries[i].Length == 0 ? null : DecodeEval(entries[i], positions[i]));
            }
            if (parts[3].Length > 0)
                foreach (var item in parts[3].Split('/'))
                {
                    int eq = item.IndexOf('=');
                    int ply = int.Parse(item[..eq]);
                    if (ply < positions.Count && DecodeEval(item[(eq + 1)..], positions[ply]) is { } e) a.Deep[ply] = e;
                }
            return a;
        }
        catch (Exception e) when (e is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    private static string Score(EvalScore s) => s.Mate is int m ? $"m{m}" : $"c{s.Centipawns}";

    private static EvalScore? ParseScore(string t) =>
        t.Length < 2 ? null : t[0] == 'm' ? EvalScore.MateIn(int.Parse(t[1..])) : EvalScore.FromCentipawns(int.Parse(t[1..]));

    public static string EncodeEval(PositionEval e) =>
        $"{Score(e.Score)},{e.BestMove?.ToUci()},{(e.SecondScore is { } s ? Score(s) : "")},{e.SecondMove?.ToUci()},{string.Join(' ', e.Line.Select(m => m.ToUci()))}";

    public static PositionEval? DecodeEval(string text, Position p)
    {
        var f = text.Split(',');
        if (f.Length < 5 || ParseScore(f[0]) is not EvalScore score) return null;
        Move? best = f[1].Length > 0 && Notation.TryParseUci(p, f[1], out var b) ? b : null;
        Move? second = f[3].Length > 0 && Notation.TryParseUci(p, f[3], out var s2) ? s2 : null;
        // The line is only read for the few positions with mistakes: rebuild it when first asked for.
        IReadOnlyList<Move> line = f[4].Length == 0 ? [] : new LazyLine(p, f[4]);
        return new PositionEval(score, best, ParseScore(f[2])) { Line = line, SecondMove = second };
    }
}

/// <summary>How hard Stockfish looks (see NOTES.md "Session 8" for the measurements behind these numbers).</summary>
/// <param name="DecidedNodes">Nodes for positions after one that was already completely decided (±7 pawns or mate).</param>
public sealed record CoachBudget(long QuickNodes, long DeepNodes, long DecidedNodes)
{
    public static readonly CoachBudget Default = new(QuickNodes: 15_000, DeepNodes: 120_000, DecidedNodes: 6_000);

    /// <summary>A position this lopsided (centipawns) is decided: a cheaper look is enough to keep it on track.</summary>
    public const int Decided = 700;
}

/// <summary>Runs the two passes on one game: quick on every position, then deeper around the player's possible mistakes.</summary>
public static class CoachAnalyser
{
    /// <summary>
    /// Analyses <paramref name="game"/> for the player <paramref name="me"/>, continuing <paramref name="existing"/> if given.
    /// <paramref name="saved"/> is called now and then with the work so far, so a reload resumes rather than restarts.
    /// </summary>
    /// <param name="bookPlies">The game's first moves that are known opening theory: those positions aren't analysed.</param>
    public static async Task<GameAnalysis> Run(Game game, Color me, GameAnalysis? existing, IAnalysisEngine engine, CoachBudget budget,
        Func<GameAnalysis, Task>? saved, CancellationToken ct, int bookPlies = 0)
    {
        var a = existing ?? new GameAnalysis();
        if (a.Done) return a;
        int n = game.Moves.Count;
        var positions = new List<Position>(n + 1);
        var p = Position.FromFen(game.StartFen);
        positions.Add(p.Clone());
        foreach (var m in game.Moves) { p.MakeMove(m); positions.Add(p.Clone()); }

        // Pass 1: every position, one line, few nodes. Skipped: book positions (an even placeholder: book moves
        // are never mistakes), and positions with a single legal move (their verdict is the next one's, flipped).
        var quick = new AnalysisLimit(Lines: 1, Nodes: budget.QuickNodes);
        var cheap = new AnalysisLimit(Lines: 1, Nodes: budget.DecidedNodes);
        while (a.Quick.Count < n + 1) a.Quick.Add(null);
        var forced = new List<int>();
        for (int ply = 0; ply <= n; ply++)
        {
            if (a.Quick[ply] is not null) continue;
            ct.ThrowIfCancellationRequested();
            if (ply < bookPlies) { a.Quick[ply] = new PositionEval(EvalScore.FromCentipawns(0), game.Moves[ply]); continue; }
            if (ply < n && positions[ply].GetLegalMoves().Count == 1) { forced.Add(ply); continue; }
            bool decided = ply > 0 && a.Quick[ply - 1] is { } prev && (prev.Score.IsMate || Math.Abs(prev.Score.Centipawns) >= CoachBudget.Decided);
            a.Quick[ply] = await engine.AnalyseAsync(positions[ply], decided ? cheap : quick, null, ct);
            if (ply % 20 == 19 && saved is not null) await saved(a);
        }
        for (int i = forced.Count - 1; i >= 0; i--)
        {
            int ply = forced[i];
            var next = a.Quick[ply + 1];
            var score = next is null ? EvalScore.FromCentipawns(0) : PlayerAnalysis.Finished(positions[ply + 1]) is { } done && done.Score.Mate == 0
                ? EvalScore.MateIn(1) : next.Score.Mate is int m ? EvalScore.MateIn(m > 0 ? -m : -m + 1) : next.Score.Negate();
            a.Quick[ply] = new PositionEval(score, game.Moves[ply]) { Line = [game.Moves[ply]] };
        }

        // Pass 2: his moves that look like mistakes (or missed chances) get a deeper look, before and after.
        var deep2 = new AnalysisLimit(Lines: 2, Nodes: budget.DeepNodes);
        var deep1 = new AnalysisLimit(Lines: 1, Nodes: budget.DeepNodes);
        foreach (int ply in Flagged(game, me, positions, a).Where(p => p >= bookPlies))
        {
            ct.ThrowIfCancellationRequested();
            if (!a.Deep.ContainsKey(ply)) a.Deep[ply] = await engine.AnalyseAsync(positions[ply], deep2, null, ct);
            if (ply + 1 <= n && !a.Deep.ContainsKey(ply + 1) && !positions[ply + 1].GetResult().IsOver)
                a.Deep[ply + 1] = await engine.AnalyseAsync(positions[ply + 1], deep1, null, ct);
        }
        a.Done = true;
        if (saved is not null) await saved(a);
        return a;
    }

    /// <summary>The plies where he moved and the quick pass saw him give away at least <see cref="CoachThresholds.FlagForDeepLook"/> win%.</summary>
    public static List<int> Flagged(Game game, Color me, IReadOnlyList<Position> positions, GameAnalysis a)
    {
        var list = new List<int>();
        for (int ply = 0; ply < game.Moves.Count; ply++)
        {
            if (positions[ply].SideToMove != me || a.Quick[ply] is not { } before) continue;
            double winBefore = before.Score.WinPercent;
            double winAfter = WinAfter(positions[ply + 1], a.Quick[ply + 1]);
            if (winBefore - winAfter >= CoachThresholds.FlagForDeepLook) list.Add(ply);
        }
        return list;
    }

    /// <summary>The mover's win% after a move, from the next position's verdict (or the result if the game ended).</summary>
    public static double WinAfter(Position after, PositionEval? evalAfter)
    {
        var r = after.GetResult();
        if (r.IsOver) return r.Outcome == GameOutcome.Draw ? 50 : 100;
        return evalAfter is null ? 50 : 100 - evalAfter.Score.WinPercent;
    }
}

/// <summary>A stored engine line (UCI moves), turned into moves on first use. The position must not change afterwards.</summary>
internal sealed class LazyLine(Position start, string uci) : IReadOnlyList<Move>
{
    private List<Move>? _moves;

    private List<Move> Moves => _moves ??= Build();

    private List<Move> Build()
    {
        var line = new List<Move>();
        var walk = start.Clone();
        foreach (var u in uci.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Notation.TryParseUci(walk, u, out var m)) break;
            line.Add(m);
            walk.MakeMove(m);
        }
        return line;
    }

    public Move this[int index] => Moves[index];
    public int Count => Moves.Count;
    public IEnumerator<Move> GetEnumerator() => Moves.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
