namespace RlChess.Engine.Coach;

/// <summary>A named tactical pattern.</summary>
public enum Motif { None, Fork, Pin, Skewer, DiscoveredAttack, BackRankMate, Mate }

/// <summary>
/// Spots named tactics in an engine line. Conservative on purpose: a pattern is named only when the
/// board shows it plainly <i>and</i> the line goes on to cash it in; otherwise <see cref="Motif.None"/>.
/// </summary>
public static class Tactics
{
    public static string Name(Motif m) => m switch
    {
        Motif.Fork => "fork", Motif.Pin => "pin", Motif.Skewer => "skewer", Motif.DiscoveredAttack => "discovered attack",
        Motif.BackRankMate => "back-rank mate", Motif.Mate => "mating attack", _ => "tactic",
    };

    /// <summary>Stable ids for links (part 2's lessons use these).</summary>
    public static string Id(Motif m) => m switch
    {
        Motif.Fork => "fork", Motif.Pin => "pin", Motif.Skewer => "skewer", Motif.DiscoveredAttack => "discovered-attack",
        Motif.BackRankMate => "back-rank-mate", Motif.Mate => "mate", _ => "none",
    };

    /// <summary>
    /// The pattern in <paramref name="line"/>, played by the side to move at <paramref name="start"/>
    /// (the attacker). <paramref name="score"/> is the engine's score for the attacker (for mates).
    /// </summary>
    public static Motif Find(Position start, IReadOnlyList<Move> line, EvalScore score)
    {
        if (line.Count == 0 || !start.IsLegal(line[0])) return Motif.None;
        var attacker = start.SideToMove;
        if (score.Mate is int m && m > 0 && m <= CoachThresholds.ShortMate)
        {
            var end = Board.Play(start, line, 2 * m - 1);
            if (end.IsCheckmate && end.SideToMove != attacker) return IsBackRankMate(end) ? Motif.BackRankMate : Motif.Mate;
            return Motif.None;
        }
        if (Board.LineGain(start, line) < CoachThresholds.MaterialSwing) return Motif.None;
        if (IsFork(start, line)) return Motif.Fork;
        if (IsDiscovered(start, line)) return Motif.DiscoveredAttack;
        if (IsSkewer(start, line)) return Motif.Skewer;
        if (IsPin(start, line)) return Motif.Pin;
        return Motif.None;
    }

    /// <summary>Checkmate by a rook or queen along the mated king's back rank, the king boxed in by its own pieces.</summary>
    public static bool IsBackRankMate(Position mated)
    {
        if (!mated.IsCheckmate) return false;
        var victim = mated.SideToMove;
        int king = mated.KingSquare(victim);
        int backRank = victim == Color.White ? 0 : 7;
        if (Square.Rank(king) != backRank) return false;
        ulong checkers = mated.AttackersTo(king, victim.Opponent());
        foreach (int c in Board.Squares(checkers))
        {
            var t = mated[c].Type();
            if (t is not (PieceType.Rook or PieceType.Queen) || Square.Rank(c) != backRank) return false;
        }
        // The squares in front of the king are blocked by its own pieces (the classic back-rank picture).
        int forward = victim == Color.White ? 1 : -1;
        int front = Square.At(Square.File(king), backRank + forward);
        return mated[front].IsColor(victim);
    }

    /// <summary>Attacker moves (indexes 2 and 4 of the line) that capture on one of <paramref name="squares"/>.</summary>
    private static bool LaterCapturesOn(Position start, IReadOnlyList<Move> line, ICollection<int> squares)
    {
        for (int i = 2; i <= 4 && i < line.Count; i += 2)
            if (line[i].IsCapture && squares.Contains(line[i].To)) return true;
        return false;
    }

    /// <summary>The first move lands a piece that attacks two or more worthwhile targets, and the line then takes one of them.</summary>
    public static bool IsFork(Position start, IReadOnlyList<Move> line)
    {
        var attacker = start.SideToMove;
        var victim = attacker.Opponent();
        var after = start.Clone();
        after.MakeMove(line[0]);
        var forker = after[line[0].To];
        int forkerValue = forker.Type() == PieceType.King ? 100 : Board.Value(forker.Type());
        var targets = new List<int>();
        foreach (int sq in Board.Squares(after.AttacksFrom(line[0].To) & after.ColorBitboard(victim)))
        {
            var t = after[sq].Type();
            if (t == PieceType.Pawn) continue;
            bool worth = t == PieceType.King || Board.Value(t) > forkerValue || !after.IsSquareAttacked(sq, victim);
            if (worth) targets.Add(sq);
        }
        if (targets.Count < 2) return false;
        // Cashing in: a later capture on a target square (the king can't be taken, so it's the other piece).
        return LaterCapturesOn(start, line, targets);
    }

    /// <summary>The first move uncovers an attack by another piece (often with check), and the line wins material.</summary>
    public static bool IsDiscovered(Position start, IReadOnlyList<Move> line)
    {
        var attacker = start.SideToMove;
        var victim = attacker.Opponent();
        int from = line[0].From;
        var after = start.Clone();
        after.MakeMove(line[0]);
        var targets = new List<int>();
        foreach (int s in Board.Squares(after.ColorBitboard(attacker)))
        {
            if (s == line[0].To) continue;
            var t = after[s].Type();
            if (t is not (PieceType.Bishop or PieceType.Rook or PieceType.Queen)) continue;
            ulong newly = after.AttacksFrom(s) & ~start.AttacksFrom(s) & after.ColorBitboard(victim);
            foreach (int target in Board.Squares(newly))
            {
                if ((Bitboards.Between[s * 64 + target] & (1UL << from)) == 0) continue;
                var tt = after[target].Type();
                if (tt == PieceType.King || Board.Value(tt) >= 3) targets.Add(target);
            }
        }
        if (targets.Count == 0) return false;
        // Either the uncovered piece takes its target, or the moved piece takes something while the victim deals with the check.
        if (LaterCapturesOn(start, line, targets)) return true;
        bool check = targets.Any(t => after[t].Type() == PieceType.King);
        return check && line.Count > 2 && line[2].IsCapture && line[2].From == line[0].To;
    }

    /// <summary>
    /// A line piece (bishop, rook, queen) attacks a valuable piece with a lesser one hiding behind it on
    /// the same line, made by the first move; the front piece moves and the line takes the one behind.
    /// </summary>
    public static bool IsSkewer(Position start, IReadOnlyList<Move> line)
    {
        var victim = start.SideToMove.Opponent();
        var after = start.Clone();
        after.MakeMove(line[0]);
        int s = line[0].To;
        if (after[s].Type() is not (PieceType.Bishop or PieceType.Rook or PieceType.Queen)) return false;
        var behind = new List<int>();
        foreach (var (front, back) in XRays(after, s, victim))
        {
            var ft = after[front].Type();
            var bt = after[back].Type();
            int fv = ft == PieceType.King ? 100 : Board.Value(ft);
            if (fv > Board.Value(bt) && Board.Value(bt) >= 3) behind.Add(back);
        }
        return behind.Count > 0 && LaterCapturesOn(start, line, behind);
    }

    /// <summary>
    /// A piece can't move without exposing a more valuable one (or the king) behind it to a line piece,
    /// and the line wins the pinned piece while it is still pinned.
    /// </summary>
    public static bool IsPin(Position start, IReadOnlyList<Move> line)
    {
        var attacker = start.SideToMove;
        var victim = attacker.Opponent();
        // Walk the line; at each attacker move that captures, check the captured piece is pinned right then
        // (standing between an attacking line piece and a more valuable piece or the king), not just at some earlier point.
        var p = start.Clone();
        for (int i = 0; i <= 4 && i < line.Count; i++)
        {
            if (!p.IsLegal(line[i])) return false;
            if (i % 2 == 0 && line[i].IsCapture && PinnedSquares(p, attacker, victim).Contains(line[i].To)) return true;
            p.MakeMove(line[i]);
        }
        return false;
    }

    /// <summary>
    /// The pin <paramref name="move"/> makes: a piece (worth 3+) of the other side that the moved piece now pins
    /// (to its king, or to something worth more), that wasn't pinned before, while the pinning piece can't simply be
    /// taken. Returns the pinned square and whether it's pinned to the king, or null.
    /// </summary>
    public static (int Square, bool ToKing)? NewPin(Position before, Move move)
    {
        var attacker = before.SideToMove;
        var victim = attacker.Opponent();
        var was = PinnedSquares(before, attacker, victim);
        var p = before.Clone();
        p.MakeMove(move);
        // The pinner can be taken without losing material: no pin to speak of.
        foreach (var reply in p.GetLegalMoves())
            if (reply.To == move.To && reply.IsCapture && Board.See(p, reply) >= 0) return null;
        foreach (var (front, back) in XRays(p, move.To, victim))
        {
            if (was.Contains(front) || p[move.To].Type() is not (PieceType.Bishop or PieceType.Rook or PieceType.Queen)) continue;
            var ft = p[front].Type();
            var bt = p[back].Type();
            if (ft == PieceType.King || Board.Value(ft) < 3) continue;
            if (bt == PieceType.King) return (front, true);
            if (Board.Value(bt) > Board.Value(ft)) return (front, false);
        }
        return null;
    }

    private static HashSet<int> PinnedSquares(Position pos, Color attacker, Color victim)
    {
        var pinned = new HashSet<int>();
        foreach (int s in Board.Squares(pos.ColorBitboard(attacker)))
        {
            if (pos[s].Type() is not (PieceType.Bishop or PieceType.Rook or PieceType.Queen)) continue;
            foreach (var (front, back) in XRays(pos, s, victim))
            {
                var ft = pos[front].Type();
                var bt = pos[back].Type();
                int bv = bt == PieceType.King ? 100 : Board.Value(bt);
                if (ft != PieceType.King && Board.Value(ft) >= 3 && bv > Board.Value(ft)) pinned.Add(front);
            }
        }
        return pinned;
    }

    /// <summary>For a line piece on <paramref name="s"/>: pairs (first victim piece hit, the victim piece right behind it) along each of its lines.</summary>
    private static IEnumerable<(int Front, int Back)> XRays(Position p, int s, Color victim)
    {
        var type = p[s].Type();
        ulong attacks = p.AttacksFrom(s) & p.ColorBitboard(victim);
        foreach (int front in Board.Squares(attacks))
        {
            ulong line = Bitboards.Line[s * 64 + front];
            bool diagonal = Square.File(s) != Square.File(front) && Square.Rank(s) != Square.Rank(front);
            if (diagonal ? type == PieceType.Rook : type == PieceType.Bishop) continue;
            // Walk on past the front piece in the same direction.
            int df = Math.Sign(Square.File(front) - Square.File(s)), dr = Math.Sign(Square.Rank(front) - Square.Rank(s));
            int f = Square.File(front) + df, r = Square.Rank(front) + dr;
            while (f is >= 0 and < 8 && r is >= 0 and < 8)
            {
                int sq = Square.At(f, r);
                if ((line & (1UL << sq)) == 0) break;
                var piece = p[sq];
                if (piece != Piece.None)
                {
                    if (piece.IsColor(victim)) yield return (front, sq);
                    break;
                }
                f += df; r += dr;
            }
        }
    }
}
