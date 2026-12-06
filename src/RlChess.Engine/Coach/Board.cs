namespace RlChess.Engine.Coach;

/// <summary>Small board helpers for the Coach's detectors: material, exchanges and "what if it were their turn".</summary>
public static class Board
{
    public static int Value(PieceType t) => t switch
    {
        PieceType.Pawn => 1, PieceType.Knight => 3, PieceType.Bishop => 3, PieceType.Rook => 5, PieceType.Queen => 9, _ => 0,
    };

    /// <summary>Material of <paramref name="side"/> minus the other side's, in pawns.</summary>
    public static int Balance(Position p, Color side)
    {
        int b = 0;
        foreach (var t in new[] { PieceType.Pawn, PieceType.Knight, PieceType.Bishop, PieceType.Rook, PieceType.Queen })
            b += Value(t) * (p.Count(t.Of(side)) - p.Count(t.Of(side.Opponent())));
        return b;
    }

    /// <summary>Knights, bishops, rooks and queens of both sides added up (for the game phase).</summary>
    public static int PieceMaterial(Position p)
    {
        int m = 0;
        foreach (var c in new[] { Color.White, Color.Black })
            foreach (var t in new[] { PieceType.Knight, PieceType.Bishop, PieceType.Rook, PieceType.Queen })
                m += Value(t) * p.Count(t.Of(c));
        return m;
    }

    /// <summary>
    /// What the side to move gains, in pawns, by making <paramref name="capture"/> and then both sides
    /// recapturing on that square with their cheapest piece for as long as it pays (a static exchange).
    /// Pinned pieces can't recapture (only legal moves are used).
    /// </summary>
    public static int See(Position p, Move capture)
    {
        int captured = capture.IsEnPassant ? 1 : Value(p[capture.To].Type());
        if (capture.IsPromotion) captured += Value(capture.Promotion) - 1;
        var q = p.Clone();
        q.MakeMove(capture);
        if (q.IsCheckmate) return 100;
        var reply = CheapestCaptureOn(q, capture.To);
        if (reply is not Move r) return captured;
        return captured - Math.Max(0, See(q, r));
    }

    private static Move? CheapestCaptureOn(Position p, int sq)
    {
        Move? best = null;
        int bestValue = int.MaxValue;
        foreach (var m in p.GetLegalMoves())
        {
            if (m.To != sq || !m.IsCapture) continue;
            int v = p[m.From].Type() == PieceType.King ? 1000 : Value(p[m.From].Type());
            if (v < bestValue) { bestValue = v; best = m; }
        }
        return best;
    }

    /// <summary>The same position with the other side to move (null if that isn't a legal position, e.g. the side to move is in check).</summary>
    public static Position? NullMove(Position p)
    {
        if (p.IsInCheck) return null;
        var f = p.ToFen().Split(' ');
        f[1] = f[1] == "w" ? "b" : "w";
        f[3] = "-";
        try { return Position.FromFen(string.Join(' ', f)); }
        catch (FormatException) { return null; }
    }

    /// <summary>
    /// How much material the side to move at <paramref name="start"/> is up after following
    /// <paramref name="line"/> until things calm down: at least 3 half-moves in, at the first point where
    /// the next move isn't a capture (at most <see cref="CoachThresholds.LinePlies"/> half-moves).
    /// Counted relative to the material at the start. A line that ends in checkmate counts as +100.
    /// </summary>
    public static int LineGain(Position start, IReadOnlyList<Move> line)
    {
        var side = start.SideToMove;
        int start0 = Balance(start, side);
        var p = start.Clone();
        int played = 0;
        for (int i = 0; i < line.Count && i < CoachThresholds.LinePlies; i++)
        {
            if (!p.IsLegal(line[i])) break;
            p.MakeMove(line[i]);
            played++;
            if (p.IsCheckmate) return p.SideToMove == side ? -100 : 100;
            if (played >= 3 && (i + 1 >= line.Count || !line[i + 1].IsCapture)) break;
        }
        return Balance(p, side) - start0;
    }

    /// <summary>
    /// Like <see cref="LineGain"/>, but looks further: the material at the last calm point (the next move isn't a
    /// capture) within <see cref="CoachThresholds.LongLinePlies"/> half-moves. Catches losses that come after a quiet
    /// move or two (a pinned piece won a few moves later). Only trusted when Stockfish's score agrees.
    /// </summary>
    public static int LongLineGain(Position start, IReadOnlyList<Move> line)
    {
        var side = start.SideToMove;
        int start0 = Balance(start, side);
        var p = start.Clone();
        int? calm = null;
        for (int i = 0; i < line.Count && i < CoachThresholds.LongLinePlies; i++)
        {
            if (!p.IsLegal(line[i])) break;
            p.MakeMove(line[i]);
            if (p.IsCheckmate) return p.SideToMove == side ? -100 : 100;
            if (i >= 2 && (i + 1 >= line.Count || !line[i + 1].IsCapture)) calm = Balance(p, side) - start0;
        }
        return calm ?? 0;
    }

    /// <summary>Plays the line (as far as it's legal) and returns where it ends.</summary>
    public static Position Play(Position start, IReadOnlyList<Move> line, int max = int.MaxValue)
    {
        var p = start.Clone();
        for (int i = 0; i < line.Count && i < max; i++)
        {
            if (!p.IsLegal(line[i])) break;
            p.MakeMove(line[i]);
        }
        return p;
    }

    public static string PieceName(PieceType t) => t switch
    {
        PieceType.Pawn => "pawn", PieceType.Knight => "knight", PieceType.Bishop => "bishop",
        PieceType.Rook => "rook", PieceType.Queen => "queen", PieceType.King => "king", _ => "piece",
    };

    public static IEnumerable<int> Squares(ulong bb)
    {
        while (bb != 0)
        {
            int sq = System.Numerics.BitOperations.TrailingZeroCount(bb);
            bb &= bb - 1;
            yield return sq;
        }
    }
}

/// <summary>Opening, middlegame or endgame (rule in <see cref="CoachThresholds.EndgameMaterial"/>).</summary>
public enum GamePhase { Opening, Middlegame, Endgame }

public static class Phases
{
    public static GamePhase Of(Position p) =>
        Board.PieceMaterial(p) <= CoachThresholds.EndgameMaterial ? GamePhase.Endgame
        : p.FullmoveNumber <= CoachThresholds.OpeningMoves ? GamePhase.Opening
        : GamePhase.Middlegame;

    public static string Name(GamePhase p) => p switch { GamePhase.Opening => "opening", GamePhase.Middlegame => "middlegame", _ => "endgame" };
}
