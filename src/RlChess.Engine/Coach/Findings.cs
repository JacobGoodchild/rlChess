using System.Globalization;

namespace RlChess.Engine.Coach;

/// <summary>One of the player's mistakes, with everything the report and the puzzles need.</summary>
public sealed record Finding
{
    public required string GameId { get; init; }
    /// <summary>Half-moves before his move (the position shown is after <see cref="Ply"/> half-moves).</summary>
    public int Ply { get; init; }
    /// <summary>"12." or "12...".</summary>
    public string MoveNumber { get; init; } = "";
    public string Played { get; init; } = "";
    public string? Best { get; init; }
    public MoveLabel Label { get; init; }
    public double WinBefore { get; init; }
    public double WinAfter { get; init; }
    public double Loss => Math.Max(0, WinBefore - WinAfter);
    public required Detection Detection { get; init; }
    public Leak Cause => Detection.Cause;
    public GamePhase Phase { get; init; }
    /// <summary>His clock before the move, and how long he spent on it (null without clock data).</summary>
    public TimeSpan? ClockBefore { get; init; }
    public TimeSpan? Spent { get; init; }
    public bool LowTime { get; init; }
    public bool Instant { get; init; }
    /// <summary>How much of his starting time was left before the move: see <see cref="ClockBuckets"/> (-1 = no clock).</summary>
    public int ClockBucket { get; init; } = -1;
    public bool ThrewWin { get; init; }
    public string Sentence { get; init; } = "";
    public string FenBefore { get; init; } = "";
    /// <summary>A puzzle made from this moment (one clearly best move), or null.</summary>
    public Puzzle? Puzzle { get; init; }

    public string Id => $"{GameId}#{Ply}";
    public bool IsBlunder => Label == MoveLabel.Blunder;


}

/// <summary>A game with its analysis turned into findings and numbers.</summary>
public sealed class AnalysedGame
{
    public required CoachGameInfo Info { get; init; }
    public required Game Game { get; init; }
    public required GameAnalysis Analysis { get; init; }
    public List<ReviewedMove> Moves { get; init; } = new();
    public List<Finding> Findings { get; init; } = new();
    public double Accuracy { get; init; }
    /// <summary>His best and worst win% during the game (positions after his moves).</summary>
    public double MaxWin { get; init; } = 50;
    public double MinWin { get; init; } = 50;
    public int MyMoves { get; init; }
    public int LowTimeMoves { get; init; }
    public int InstantMoves { get; init; }
    public int TimedMoves { get; init; }
    /// <summary>His timed moves per clock bucket (see <see cref="ClockBuckets"/>).</summary>
    public int[] BucketMoves { get; init; } = new int[ClockBuckets.Names.Length];
    public OpeningBook.Opening? Opening { get; init; }
    /// <summary>His win% after move 10 (null if the game was shorter).</summary>
    public double? OpeningWin { get; init; }
    public Color Me => Info.Me;
    public DateTime When => Info.EndUtc;

    /// <summary>For a lost game: the mistake that decided it (his biggest loss of win%), if there was one.</summary>
    public Finding? Decisive => Info.Score < 0.5 ? Findings.OrderByDescending(f => f.Loss).FirstOrDefault() : null;

    /// <summary>Builds everything from a stored game and its finished analysis.</summary>
    public static AnalysedGame Build(CoachGameInfo info, PgnGame pgn, GameAnalysis analysis, OpeningBook? book)
    {
        var game = pgn.Game;
        int n = game.Moves.Count;
        var me = info.Me;
        var positions = new List<Position>(n + 1);
        var p = Position.FromFen(game.StartFen);
        positions.Add(p.Clone());
        foreach (var m in game.Moves) { p.MakeMove(m); positions.Add(p.Clone()); }

        int bookPlies = book?.BookPlies(game) ?? 0;
        var moves = new List<ReviewedMove>(n);
        var findings = new List<Finding>();
        var whiteWin = new List<double>(n + 1);
        for (int ply = 0; ply <= n; ply++)
        {
            double w = analysis.At(ply)?.Score.WinPercent ?? 50;
            whiteWin.Add(positions[ply].SideToMove == Color.White ? w : 100 - w);
        }

        var clock = info.Clock;
        double maxWin = 50, minWin = 50;
        int myMoves = 0, low = 0, instant = 0, timed = 0;
        var buckets = new int[ClockBuckets.Names.Length];
        for (int ply = 0; ply < n; ply++)
        {
            var before = positions[ply];
            var eb = analysis.At(ply) ?? new PositionEval(EvalScore.FromCentipawns(0), null);
            var ea = analysis.At(ply + 1);
            var last = ply > 0 ? moves[ply - 1].Label : MoveLabel.None;
            var r = MoveReview.Classify(before, game.Moves[ply], eb, ea, isBook: ply < bookPlies, opponentLastLabel: last);
            moves.Add(r);
            if (before.SideToMove != me) continue;

            myMoves++;
            maxWin = Math.Max(maxWin, r.WinAfter);
            minWin = Math.Min(minWin, r.WinAfter);
            // Clock: his time before this move is his clock after his previous move (or the start).
            TimeSpan? clockBefore = null, spent = null;
            if (clock is { } c && pgn.Clocks.Count == n)
            {
                clockBefore = ply >= 2 ? pgn.Clocks[ply - 2] : c.Start;
                if (clockBefore is { } cb && pgn.Clocks[ply] is { } after) spent = cb - after + c.Increment;
            }
            bool isLow = clock is { } cc && clockBefore is { } b2 && b2 < CoachThresholds.LowTime(cc.Start);
            bool isInstant = spent is { } s && s < CoachThresholds.Instant;
            int bucket = clock is { } c3 && clockBefore is { } b3 ? ClockBuckets.Of(b3, c3.Start, isLow) : -1;
            if (bucket >= 0) buckets[bucket]++;
            if (clockBefore is not null) timed++;
            if (isLow) low++;
            if (isInstant) instant++;

            if (r.Loss < CoachThresholds.MistakeLoss || r.Label == MoveLabel.Book) continue;
            var detection = Detector.Classify(before, game.Moves[ply], eb, ea, r.Label);
            var f = new Finding
            {
                GameId = info.Id, Ply = ply,
                MoveNumber = before.SideToMove == Color.White ? $"{before.FullmoveNumber}." : $"{before.FullmoveNumber}...",
                Played = Notation.ToSan(before, game.Moves[ply]),
                Best = eb.BestMove is Move bm && bm != game.Moves[ply] && before.IsLegal(bm) ? Notation.ToSan(before, bm) : null,
                Label = r.Label, WinBefore = r.WinBefore, WinAfter = r.WinAfter,
                Detection = detection, Phase = Phases.Of(before),
                ClockBefore = clockBefore, Spent = spent, LowTime = isLow, Instant = isInstant, ClockBucket = bucket,
                ThrewWin = r.WinBefore >= CoachThresholds.Winning && r.WinAfter <= CoachThresholds.ThrownTo,
                FenBefore = before.ToFen(),
            };
            f = f with
            {
                Sentence = CoachText.Sentence(f, before, game, ply, eb, ea),
                Puzzle = MakePuzzle(info, game, positions, ply, eb, f),
            };
            findings.Add(f);
        }

        double? openingWin = null;
        int op = CoachThresholds.OpeningEvalPly;
        if (n >= op && analysis.At(op) is { } oe)
            openingWin = positions[op].SideToMove == me ? oe.Score.WinPercent : 100 - oe.Score.WinPercent;

        return new AnalysedGame
        {
            Info = info, Game = game, Analysis = analysis, Moves = moves, Findings = findings,
            Accuracy = MoveReview.GameAccuracy(whiteWin, moves, me),
            MaxWin = maxWin, MinWin = minWin, MyMoves = myMoves, LowTimeMoves = low, InstantMoves = instant, TimedMoves = timed, BucketMoves = buckets,
            Opening = book?.NameAt(game, Math.Min(n, 24)), OpeningWin = openingWin,
        };
    }

    /// <summary>A one-move puzzle from a mistake, if the better move was clearly the only good one.</summary>
    private static Puzzle? MakePuzzle(CoachGameInfo info, Game game, List<Position> positions, int ply, PositionEval eb, Finding f)
    {
        if (ply < 1 || eb.BestMove is not Move best || best == game.Moves[ply] || eb.SecondScore is not EvalScore second) return null;
        if (eb.Score.WinPercent - second.WinPercent < CoachThresholds.PuzzleGap) return null;
        var setup = positions[ply - 1];
        var moves = new List<string> { game.Moves[ply - 1].ToUci(), best.ToUci() };
        string date = info.EndUtc.ToLocalTime().ToString("d MMM", CultureInfo.InvariantCulture);
        string note = $"From your {info.TimeControlText} game vs {info.Opponent}, {date} (move {f.MoveNumber.TrimEnd('.')}). You played {f.Played}.";
        // A stable id that survives reloads (string.GetHashCode changes from run to run).
        string id = "c" + StableHash($"{info.Id}#{ply}");
        return new Puzzle(id, setup.ToFen(), moves, 0, ["coach", Leaks.Id(f.Cause)]) { Note = note };
    }

    /// <summary>FNV-1a, as 8 hex digits: the same on every run (unlike string.GetHashCode).</summary>
    public static string StableHash(string s)
    {
        uint h = 2166136261;
        foreach (char c in s) { h ^= c; h *= 16777619; }
        return h.ToString("x8");
    }
}

/// <summary>Clock situations for the Time chart: how much of the starting time was left before a move.</summary>
public static class ClockBuckets
{
    public static readonly string[] Names = ["Over half left", "A quarter to half", "Under a quarter", "Low on time"];

    public static int Of(TimeSpan left, TimeSpan start, bool low)
    {
        if (low) return 3;
        double share = start.TotalSeconds <= 0 ? 1 : left.TotalSeconds / start.TotalSeconds;
        return share >= 0.5 ? 0 : share >= 0.25 ? 1 : 2;
    }
}
