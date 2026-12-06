namespace RlChess.Engine.Coach;

/// <summary>
/// Every number the Coach uses to decide what counts as what, in one place. Win% is the mover's
/// chance of winning from 0 to 100 (see <see cref="WinChances"/>); material is in pawns
/// (knight and bishop 3, rook 5, queen 9).
/// </summary>
public static class CoachThresholds
{
    /// <summary>
    /// A move is looked at as a mistake when it gives away at least this much win% (the same step as
    /// <see cref="MoveReview"/>'s "Mistake", so the Coach and the game review agree).
    /// </summary>
    public const double MistakeLoss = MoveReview.InaccuracyBelow;

    /// <summary>A blunder (same as game review).</summary>
    public const double BlunderLoss = MoveReview.MistakeBelow;

    /// <summary>
    /// The quick first pass is shallow and a bit noisy, so it flags slightly more than a mistake for a
    /// deeper second look; the deeper look then decides.
    /// </summary>
    public const double FlagForDeepLook = 7;

    /// <summary>
    /// Material counts as really lost only if the opponent comes out at least this far ahead (2 pawns):
    /// a piece for nothing, or a piece for a pawn. Smaller swings are left as "other".
    /// </summary>
    public const int MaterialSwing = 2;

    /// <summary>A mate counts as "mate in a few" (a named tactic) up to this many moves.</summary>
    public const int ShortMate = 3;

    /// <summary>How far along Stockfish's line to look for the material to settle (half-moves).</summary>
    public const int LinePlies = 10;
    /// <summary>How far the second, longer look at a line goes (half-moves), for material lost after a quiet move or two.</summary>
    public const int LongLinePlies = 16;
    /// <summary>The longer look only counts when Stockfish agrees: the opponent at least this much better after his move (centipawns).</summary>
    public const int LongLineEval = 150;

    /// <summary>"Winning" for "threw away a winning position" and for converting: 80% (about +2.5 pawns).</summary>
    public const double Winning = 80;

    /// <summary>A winning position counts as thrown away when it drops to this or worse (about equal).</summary>
    public const double ThrownTo = 50;

    /// <summary>"Losing" for "saved a lost position": 20% (about −2.5 pawns).</summary>
    public const double Losing = 20;

    /// <summary>
    /// A mistake becomes a puzzle only when the best move was clearly better than every other move:
    /// at least this much win% ahead of the second-best (so the puzzle has one right answer).
    /// </summary>
    public const double PuzzleGap = 20;

    /// <summary>Moves made in less than this were played "instantly".</summary>
    public static readonly TimeSpan Instant = TimeSpan.FromSeconds(2);

    /// <summary>
    /// "Low on time": less than 10% of the starting time left, but never counting more than 30 s as
    /// low (in a 10-minute game a minute left is fine) or less than 5 s (in bullet, 6 s is already low).
    /// </summary>
    public static TimeSpan LowTime(TimeSpan start) =>
        TimeSpan.FromSeconds(Math.Clamp(start.TotalSeconds * 0.10, 5, 30));

    /// <summary>
    /// Game phase rule: it's the endgame once the pieces other than pawns and kings add up to 26 or
    /// less for both sides together (the start has 62: e.g. rook + bishop each, or queen + rook each
    /// without minors, is an endgame); before that, the first 10 moves are the opening; the rest is the middlegame.
    /// </summary>
    public const int EndgameMaterial = 26;
    public const int OpeningMoves = 10;

    /// <summary>The ply at which the opening's evaluation is read ("how am I out of the opening?"): after move 10.</summary>
    public const int OpeningEvalPly = 20;
}
