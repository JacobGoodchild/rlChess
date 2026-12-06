namespace RlChess.Engine;

/// <summary>Labels for moves in a game review (best first, then the bad ones).</summary>
public enum MoveLabel
{
    None,
    Brilliant,
    Great,
    Best,
    Excellent,
    Good,
    Book,
    Inaccuracy,
    Mistake,
    Miss,
    Blunder,
}

/// <summary>An engine's verdict on one position, from the point of view of the side to move.</summary>
/// <param name="Score">The score of the best move.</param>
/// <param name="BestMove">The engine's best move (null if the game is over).</param>
/// <param name="SecondScore">The score of the second-best move, if the engine looked at two (used for "only move").</param>
public sealed record PositionEval(EvalScore Score, Move? BestMove, EvalScore? SecondScore = null)
{
    /// <summary>The engine's expected line starting with <see cref="BestMove"/>, if it reported one (may be empty).</summary>
    public IReadOnlyList<Move> Line { get; init; } = [];

    /// <summary>The second-best move, when the engine looked at two.</summary>
    public Move? SecondMove { get; init; }
}

/// <summary>The review of one move.</summary>
/// <param name="WinBefore">Mover's win% before the move (with best play).</param>
/// <param name="WinAfter">Mover's win% after the move actually played.</param>
public sealed record ReviewedMove(Move Move, Color Mover, MoveLabel Label, double WinBefore, double WinAfter, double Accuracy, bool Sacrifice)
{
    /// <summary>How much winning chance the move gave away (0 = none).</summary>
    public double Loss => Math.Max(0, WinBefore - WinAfter);
}

/// <summary>
/// Game review: labels each move by how much it changed the mover's winning chances
/// (see <see cref="WinChances"/>), and works out each player's accuracy. The rules are listed in the
/// README ("Game review").
/// </summary>
public static class MoveReview
{
    /// <summary>Win% given away for each label (lichess uses the same steps: 5 / 10 / 15).</summary>
    public const double ExcellentBelow = 2, GoodBelow = 5, InaccuracyBelow = 10, MistakeBelow = 15;
    /// <summary>A move is the "only move" if the next best one would lose at least this much win%.</summary>
    public const double OnlyMoveGap = 12;

    /// <summary>Labels one move.</summary>
    /// <param name="before">The position before the move.</param>
    /// <param name="move">The move played.</param>
    /// <param name="evalBefore">The engine's view of <paramref name="before"/> (side to move = the mover).</param>
    /// <param name="evalAfter">The engine's view after the move (side to move = the opponent). Ignored if the game ended.</param>
    /// <param name="isBook">The move is a known opening move.</param>
    /// <param name="opponentLastLabel">The label of the opponent's previous move (to spot a missed chance).</param>
    public static ReviewedMove Classify(Position before, Move move, PositionEval evalBefore, PositionEval? evalAfter,
        bool isBook = false, MoveLabel opponentLastLabel = MoveLabel.None)
    {
        var mover = before.SideToMove;
        var after = before.Clone();
        after.MakeMove(move);

        double winBefore = evalBefore.Score.WinPercent;
        double winAfter = AfterWin(after, evalAfter);
        // When the move was the engine's second choice, the same search already scored it: trust the
        // gentler of the two views (the search after the move can wobble by a few % on its own).
        if (evalBefore.SecondMove is Move sm && sm == move && evalBefore.SecondScore is EvalScore s2 && !after.GetResult().IsOver)
            winAfter = Math.Max(winAfter, s2.WinPercent);
        double loss = Math.Max(0, winBefore - winAfter);
        double accuracy = WinChances.MoveAccuracy(winBefore, winAfter);
        int legalMoves = isBook ? 0 : before.GetLegalMoves().Count;
        // The sacrifice check is the costly part: only made when the move could be brilliant (otherwise false).
        // A sacrifice that forces mate is brilliant even when the game was already won.
        bool matingSac = evalBefore.Score.Mate is > 0 && evalBefore.BestMove == move;
        bool sacrifice = !isBook && loss < ExcellentBelow && winAfter >= 50 && (winBefore < 95 || matingSac) && IsSacrifice(before, move);
        // The engine's own choice counts as best, unless deeper analysis after it disagrees a lot.
        bool isBest = evalBefore.BestMove is Move b && b == move && loss < GoodBelow || loss < 0.5;

        MoveLabel label;
        if (isBook) label = MoveLabel.Book;
        else if (legalMoves == 1) label = MoveLabel.Best; // forced: nothing to choose
        else if (sacrifice) label = MoveLabel.Brilliant;
        // Walking into a forced mate that wasn't there before is always a blunder, however lost the position was.
        else if (evalAfter?.Score.Mate is > 0 && evalBefore.Score.Mate is not (< 0) && evalBefore.BestMove != move && !after.GetResult().IsOver)
            label = MoveLabel.Blunder;
        else if (IsOnlyMove(before, move, after, evalBefore, winBefore, loss)) label = MoveLabel.Great;
        else if (isBest) label = MoveLabel.Best;
        else if (loss < ExcellentBelow) label = MoveLabel.Excellent;
        else if (loss < GoodBelow) label = MoveLabel.Good;
        else if (loss >= InaccuracyBelow && opponentLastLabel is MoveLabel.Mistake or MoveLabel.Blunder && winAfter >= 35 && winBefore >= 60)
            label = MoveLabel.Miss; // the opponent handed over a chance, and this move let most of it go
        else if (loss < InaccuracyBelow) label = MoveLabel.Inaccuracy;
        else if (loss < MistakeBelow) label = MoveLabel.Mistake;
        else label = MoveLabel.Blunder;

        return new ReviewedMove(move, mover, label, winBefore, winAfter, accuracy, sacrifice);
    }

    /// <summary>
    /// "Great": the move is (as good as) the engine's choice, every other move was much worse (by the
    /// same search, so the two scores are comparable), and the position wasn't already lost or totally won.
    /// Obvious moves don't count: mate in one, or simply taking a piece that was there for the taking.
    /// </summary>
    private static bool IsOnlyMove(Position before, Move move, Position after, PositionEval evalBefore, double winBefore, double loss)
    {
        if (loss >= ExcellentBelow || evalBefore.SecondScore is not EvalScore second) return false;
        if (evalBefore.BestMove is Move b && b != move && loss >= 1) return false;
        if (winBefore - second.WinPercent < OnlyMoveGap || winBefore < 30 || winBefore >= 97) return false;
        if (after.IsCheckmate) return false;
        if (move.IsCapture && Coach.Board.See(before, move) >= 2) return false;
        return true;
    }

    /// <summary>Mover's win% after the move: from the game result if it ended, else the engine's view (flipped).</summary>
    private static double AfterWin(Position after, PositionEval? evalAfter)
    {
        var result = after.GetResult();
        if (result.IsOver)
        {
            if (result.Outcome == GameOutcome.Draw) return 50;
            return 100; // the mover can only have won by moving (checkmate)
        }
        return evalAfter is null ? 50 : 100 - evalAfter.Score.WinPercent;
    }

    private static int Value(PieceType t) => t switch
    {
        PieceType.Pawn => 1, PieceType.Knight => 3, PieceType.Bishop => 3, PieceType.Rook => 5, PieceType.Queen => 9, _ => 0,
    };

    /// <summary>
    /// True if the move gives up material: after it, the opponent can win at least 2 points more than
    /// the move captured (a piece left where it can be taken for free, or by something much cheaper),
    /// not counting material that was already under attack before the move.
    /// Only knights, bishops, rooks and queens count as sacrificed (pawns don't).
    /// </summary>
    public static bool IsSacrifice(Position before, Move move)
    {
        var mover = before.SideToMove;
        int captured = move.IsEnPassant ? 1 : Value(before[move.To].Type());
        var after = before.Clone();
        after.MakeMove(move);
        if (after.GetResult().IsOver) return false;
        // Material that was already under attack before the move doesn't count as sacrificed by it.
        return MaxLoss(after, mover) - captured - ThreatenedBefore(before) >= 2;
    }

    /// <summary>What the opponent could already win from the mover before the move (as if it were their turn).</summary>
    private static int ThreatenedBefore(Position before)
    {
        if (before.IsInCheck) return 0;
        var f = before.ToFen().Split(' ');
        f[1] = f[1] == "w" ? "b" : "w";
        f[3] = "-";
        try { return MaxLoss(Position.FromFen(string.Join(' ', f)), before.SideToMove); }
        catch (FormatException) { return 0; }
    }

    /// <summary>The most material <paramref name="victim"/> can lose to a single capture by the side to move.</summary>
    private static int MaxLoss(Position p, Color victim)
    {
        int worst = 0;
        foreach (var m in p.GetLegalMoves())
        {
            if (!m.IsCapture || m.IsEnPassant) continue;
            int v = Value(p[m.To].Type());
            if (v < 3) continue;
            int attacker = Value(p[m.From].Type());
            // Defended: they lose their capturing piece back (a king can't take a defended piece at all).
            var test = p.Clone();
            test.MakeMove(m);
            bool defended = test.IsSquareAttacked(m.To, victim);
            int loss = defended ? v - attacker : v;
            worst = Math.Max(worst, loss);
        }
        return worst;
    }

    /// <summary>
    /// A player's accuracy over a game (0 to 100), like lichess: the average of a volatility-weighted
    /// mean and a harmonic mean of their move accuracies, so a single blunder in a sharp position
    /// counts for more than slack moves in a dead-drawn one.
    /// </summary>
    /// <param name="whiteWin">White's win% at each position of the game (start position first).</param>
    /// <param name="moves">The reviewed moves, in order.</param>
    public static double GameAccuracy(IReadOnlyList<double> whiteWin, IReadOnlyList<ReviewedMove> moves, Color player)
    {
        if (moves.Count == 0) return 100;
        int window = Math.Clamp(moves.Count / 10, 2, 8);
        double weightSum = 0, weighted = 0, inverseSum = 0;
        int n = 0;
        for (int i = 0; i < moves.Count; i++)
        {
            if (moves[i].Mover != player) continue;
            // Volatility: how much the evaluation swings around this move.
            int lo = Math.Max(0, i + 1 - window), hi = Math.Min(whiteWin.Count - 1, Math.Max(lo + window, i + 1));
            var slice = new List<double>();
            for (int k = lo; k <= hi; k++) slice.Add(whiteWin[k]);
            double mean = slice.Average();
            double sd = Math.Sqrt(slice.Sum(x => (x - mean) * (x - mean)) / slice.Count);
            double w = Math.Clamp(sd, 0.5, 12);
            double acc = moves[i].Accuracy;
            weighted += acc * w;
            weightSum += w;
            inverseSum += 1 / Math.Max(acc, 1);
            n++;
        }
        if (n == 0) return 100;
        double harmonic = n / inverseSum;
        return Math.Clamp((weighted / weightSum + harmonic) / 2, 0, 100);
    }
}
