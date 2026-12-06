namespace RlChess.Engine.Coach;

/// <summary>The kinds of mistake the Coach tracks. Each has a stable id (<see cref="Leaks.Id"/>) for links.</summary>
public enum Leak
{
    None,
    /// <summary>His move put a piece where it could be taken, or took away its defence.</summary>
    HungPiece,
    /// <summary>The opponent already threatened something before his move, and his move didn't deal with it.</summary>
    MissedThreat,
    /// <summary>His move allowed a named tactic (fork, pin, skewer, discovered attack, mate).</summary>
    TacticAgainst,
    /// <summary>He had a clearly winning tactic of his own and played something else.</summary>
    MissedTactic,
    /// <summary>A clearly winning position (80%+) dropped to equal or worse in one move.</summary>
    ThrewWin,
    /// <summary>Mistakes made with little time left on the clock.</summary>
    TimeTrouble,
    /// <summary>Stockfish's reply wins at least 2 pawns' worth through a short forcing line that isn't one of the named patterns.</summary>
    LostMaterial,
    /// <summary>After his move the opponent has a forced mate (longer than a "mate in a few" tactic).</summary>
    MatingAttack,
    /// <summary>In a pawn ending, his move let an enemy passed pawn run through (the king can no longer catch it).</summary>
    PawnRace,
    /// <summary>The opponent had just made a mistake and his reply let the chance go (game review's "Miss").</summary>
    MissedChance,
    /// <summary>A mistake in the endgame that isn't a tactic: technique (king activity, pawn moves, trades).</summary>
    Endgame,
    /// <summary>A quiet mistake in the first moves (no tactic): development, pawn moves, the queen out too early.</summary>
    OpeningSlip,
    /// <summary>A mistake the detectors couldn't name confidently.</summary>
    Other,
}

public static class Leaks
{
    public static string Id(Leak l) => l switch
    {
        Leak.HungPiece => "hung-piece", Leak.MissedThreat => "missed-threat", Leak.TacticAgainst => "tactic-against",
        Leak.MissedTactic => "missed-tactic", Leak.ThrewWin => "threw-win", Leak.TimeTrouble => "time-trouble",
        Leak.LostMaterial => "lost-material", Leak.MatingAttack => "mating-attack", Leak.PawnRace => "pawn-race",
        Leak.MissedChance => "missed-chance", Leak.Endgame => "endgame", Leak.OpeningSlip => "opening-slip", _ => "other",
    };

    public static Leak FromId(string id) => Enum.GetValues<Leak>().FirstOrDefault(l => l != Leak.None && Id(l) == id, Leak.None);

    public static string Title(Leak l) => l switch
    {
        Leak.HungPiece => "Hanging pieces",
        Leak.MissedThreat => "Missed threats",
        Leak.TacticAgainst => "Walking into tactics",
        Leak.MissedTactic => "Missed wins",
        Leak.ThrewWin => "Throwing away winning positions",
        Leak.TimeTrouble => "Mistakes when low on time",
        Leak.LostMaterial => "Losing material to forcing lines",
        Leak.MatingAttack => "Allowing a mating attack",
        Leak.PawnRace => "Losing pawn races",
        Leak.MissedChance => "Not punishing their mistakes",
        Leak.Endgame => "Endgame technique",
        Leak.OpeningSlip => "Opening slips",
        _ => "Other (positional)",
    };

    /// <summary>The causes a mistake can have (one each). "Threw away a win" and "low on time" are stats, not causes.</summary>
    public static readonly Leak[] Causes =
    [
        Leak.HungPiece, Leak.MissedThreat, Leak.TacticAgainst, Leak.LostMaterial, Leak.MatingAttack, Leak.PawnRace,
        Leak.MissedTactic, Leak.MissedChance, Leak.Endgame, Leak.OpeningSlip, Leak.Other,
    ];

    /// <summary>Id for a motif seen from one side: "fork-against" (he fell for it) or "fork-missed" (he missed it).</summary>
    public static string MotifId(Motif m, bool against) => $"{Tactics.Id(m)}-{(against ? "against" : "missed")}";
}

/// <summary>What one mistake was, as far as the detectors can tell.</summary>
/// <param name="Cause">The main reason (never <see cref="Leak.ThrewWin"/> or <see cref="Leak.TimeTrouble"/>: those are extra flags).</param>
/// <param name="Motif">The tactic involved, if one was clearly there.</param>
/// <param name="PieceLost">His piece that was lost (for hung pieces, threats and tactics against him).</param>
/// <param name="Square">Where that piece stood (or -1).</param>
/// <param name="Punish">The opponent's punishing reply (Stockfish's best move after his move).</param>
/// <param name="Threat">For a missed threat: the move the opponent was threatening.</param>
public sealed record Detection(Leak Cause, Motif Motif, PieceType PieceLost, int Square, Move? Punish, Move? Threat);

/// <summary>
/// Works out <i>why</i> a move was a mistake, from the position and Stockfish's lines. Conservative:
/// when the signs aren't clear the answer is <see cref="Leak.Other"/>.
/// </summary>
public static class Detector
{
    /// <param name="before">The position before his move (he is to move).</param>
    /// <param name="played">His move.</param>
    /// <param name="evalBefore">Stockfish on <paramref name="before"/> (ideally two lines, with the best line).</param>
    /// <param name="evalAfter">Stockfish on the position after his move (the opponent's best reply and line).</param>
    /// <param name="label">Game review's label for the move (a "Miss" means the opponent had just blundered).</param>
    public static Detection Classify(Position before, Move played, PositionEval evalBefore, PositionEval? evalAfter, MoveLabel label = MoveLabel.None)
    {
        var d = ClassifyTactical(before, played, evalBefore, evalAfter);
        if (d.Cause != Leak.Other) return d;
        if (label == MoveLabel.Miss) return d with { Cause = Leak.MissedChance };
        if (Phases.Of(before) == GamePhase.Endgame) return d with { Cause = Leak.Endgame };
        if (Phases.Of(before) == GamePhase.Opening) return d with { Cause = Leak.OpeningSlip };
        return d;
    }

    private static Detection ClassifyTactical(Position before, Move played, PositionEval evalBefore, PositionEval? evalAfter)
    {
        var after = before.Clone();
        after.MakeMove(played);
        if (after.GetResult().IsOver) return new Detection(Leak.Other, Motif.None, PieceType.None, -1, null, null);

        var threat = FindThreat(before);

        if (evalAfter is { BestMove: Move punish } && after.IsLegal(punish))
        {
            var line = evalAfter.Line.Count > 0 && evalAfter.Line[0] == punish ? evalAfter.Line : new[] { punish };
            int gain = Board.LineGain(after, line);
            bool shortMate = evalAfter.Score.Mate is int m && m > 0 && m <= CoachThresholds.ShortMate;

            if (shortMate)
            {
                var motif = Tactics.Find(after, line, evalAfter.Score);
                // The mate was already there before his move: he missed the threat.
                if (threat is { IsMate: true }) return new Detection(Leak.MissedThreat, motif, PieceType.King, -1, punish, threat.Move);
                if (motif != Motif.None) return new Detection(Leak.TacticAgainst, motif, PieceType.King, -1, punish, null);
            }
            // A longer forced mate that wasn't there before his move.
            if (evalAfter.Score.Mate is int longMate && longMate > 0 && evalBefore.Score.Mate is not (< 0))
                return new Detection(Leak.MatingAttack, Motif.None, PieceType.King, -1, punish, null);
            if (PawnRaceLost(before, after) is int pawnSq)
                return new Detection(Leak.PawnRace, Motif.None, PieceType.Pawn, pawnSq, punish, null);
            else if (gain >= CoachThresholds.MaterialSwing)
            {
                // The punishing move simply takes one of his pieces, and he can't win enough back.
                // A trade isn't a hanging piece: if his move took something on that square, that counts too.
                int tookFirst = punish.To == played.To && played.IsCapture ? (played.IsEnPassant ? 1 : Board.Value(before[played.To].Type())) : 0;
                if (punish.IsCapture && !punish.IsEnPassant && after[punish.To].Type() is var lost && Board.Value(lost) >= 3
                    && Board.See(after, punish) - tookFirst >= CoachThresholds.MaterialSwing)
                {
                    bool wasHanging = punish.To != played.To && threat is { IsMate: false } t && t.Move.To == punish.To;
                    return new Detection(wasHanging ? Leak.MissedThreat : Leak.HungPiece, Motif.None, lost, punish.To, punish, wasHanging ? threat!.Move : null);
                }
                var motif = Tactics.Find(after, line, evalAfter.Score);
                if (motif != Motif.None)
                {
                    var (piece, sq) = FirstLoss(after, line);
                    return new Detection(Leak.TacticAgainst, motif, piece, sq, punish, null);
                }
                // The threat that was already on the board is what got cashed in.
                if (threat is { IsMate: false } t2 && LineCapturesOn(line, t2.Move.To, attackerMovesOnly: true) && t2.Move.To != played.To
                    && before[t2.Move.To].IsColor(before.SideToMove))
                    return new Detection(Leak.MissedThreat, Motif.None, before[t2.Move.To].Type(), t2.Move.To, punish, t2.Move);
                // Material goes, but not by a pattern we can name: say just that.
                var (lostPiece, lostSq) = FirstLoss(after, line);
                return new Detection(Leak.LostMaterial, Motif.None, lostPiece, lostSq, punish, null);
            }
            // The reply pins one of his pieces and Stockfish agrees it's bad: pinned to the king, or the material
            // really goes later in the line.
            else if (evalAfter.Score is { IsMate: false } sp && sp.Centipawns >= CoachThresholds.LongLineEval
                     && Tactics.NewPin(after, punish) is { } pin
                     && (pin.ToKing || Board.LongLineGain(after, line) >= CoachThresholds.MaterialSwing))
            {
                return new Detection(Leak.TacticAgainst, Motif.Pin, Board.Play(after, [punish])[pin.Square].Type(), pin.Square, punish, null);
            }
            // The material goes a few moves later, after a quiet move or two (and Stockfish's score agrees).
            else if (evalAfter.Score is { IsMate: false } sc && sc.Centipawns >= CoachThresholds.LongLineEval
                     && Board.LongLineGain(after, line) >= CoachThresholds.MaterialSwing)
            {
                var (lostPiece, lostSq) = FirstLoss(after, line, CoachThresholds.LongLinePlies);
                return new Detection(Leak.LostMaterial, Motif.None, lostPiece, lostSq, punish, null);
            }
        }

        // Nothing bad happened to him directly: did he miss a win of his own? Stockfish's best line mates
        // quickly or wins at least 2 pawns' worth of material (there may be more than one way to do it).
        if (evalBefore.BestMove is Move best && best != played)
        {
            var line = evalBefore.Line.Count > 0 && evalBefore.Line[0] == best ? evalBefore.Line : new[] { best };
            bool mate = evalBefore.Score.Mate is int m && m > 0 && m <= CoachThresholds.ShortMate;
            // What his move actually got (after the opponent's best reply line), compared with the best line.
            var me = before.SideToMove;
            int got = Board.Balance(Board.Play(after, evalAfter?.Line ?? [], 4), me) - Board.Balance(before, me);
            if (mate || Board.LineGain(before, line) >= CoachThresholds.MaterialSwing && Board.LineGain(before, line) - got >= CoachThresholds.MaterialSwing)
                return new Detection(Leak.MissedTactic, Tactics.Find(before, line, evalBefore.Score), PieceType.None, -1, null, null);
        }

        return new Detection(Leak.Other, Motif.None, PieceType.None, -1, evalAfter?.BestMove, null);
    }

    /// <summary>
    /// Pawn races (only when his side has nothing but king and pawns): an enemy passed pawn that his king could
    /// catch before his move (him to move) but can't after it (rule of the square). Returns that pawn's square.
    /// </summary>
    public static int? PawnRaceLost(Position before, Position after)
    {
        var me = before.SideToMove;
        var them = me.Opponent();
        foreach (var t in new[] { PieceType.Knight, PieceType.Bishop, PieceType.Rook, PieceType.Queen })
            if (after.Count(t.Of(me)) > 0) return null;
        foreach (int sq in Board.Squares(after.PieceBitboard(PieceType.Pawn.Of(them))))
        {
            if (!IsPassed(after, sq, them)) continue;
            bool caughtBefore = before[sq] == PieceType.Pawn.Of(them) && CanCatch(before, sq, them, defenderToMove: true);
            if (caughtBefore && !CanCatch(after, sq, them, defenderToMove: false)) return sq;
        }
        return null;
    }

    private static bool IsPassed(Position p, int sq, Color owner)
    {
        int dir = owner == Color.White ? 1 : -1, file = Square.File(sq);
        for (int r = Square.Rank(sq) + dir; r is >= 0 and < 8; r += dir)
            for (int f = Math.Max(0, file - 1); f <= Math.Min(7, file + 1); f++)
                if (p[Square.At(f, r)] == PieceType.Pawn.Of(owner.Opponent())) return false;
        return true;
    }

    /// <summary>Rule of the square: can the defending king reach the queening square in time?</summary>
    private static bool CanCatch(Position p, int sq, Color owner, bool defenderToMove)
    {
        int promoRank = owner == Color.White ? 7 : 0;
        int startRank = owner == Color.White ? 1 : 6;
        int steps = Math.Abs(promoRank - Square.Rank(sq)) - (Square.Rank(sq) == startRank ? 1 : 0);
        int king = p.KingSquare(owner.Opponent());
        int promo = Square.At(Square.File(sq), promoRank);
        int dist = Math.Max(Math.Abs(Square.File(king) - Square.File(promo)), Math.Abs(Square.Rank(king) - Square.Rank(promo)));
        return dist - (defenderToMove ? 1 : 0) <= steps;
    }

    /// <summary>A threat the opponent had before his move (as if it were their turn): mate in one, or winning material.</summary>
    public sealed record ThreatInfo(Move Move, bool IsMate, int Gain);

    /// <summary>
    /// What the opponent threatened in <paramref name="before"/> (him to move): a mate in one, or a capture
    /// that wins at least <see cref="CoachThresholds.MaterialSwing"/> by static exchange. Null if nothing (or he's in check).
    /// </summary>
    public static ThreatInfo? FindThreat(Position before)
    {
        var them = Board.NullMove(before);
        if (them is null) return null;
        ThreatInfo? best = null;
        foreach (var m in them.GetLegalMoves())
        {
            them.MakeMove(m);
            bool mate = them.IsCheckmate;
            them.UndoMove();
            if (mate) return new ThreatInfo(m, true, 100);
            if (!m.IsCapture) continue;
            int see = Board.See(them, m);
            if (see >= CoachThresholds.MaterialSwing && (best is null || see > best.Gain)) best = new ThreatInfo(m, false, see);
        }
        return best;
    }

    private static bool LineCapturesOn(IReadOnlyList<Move> line, int sq, bool attackerMovesOnly)
    {
        for (int i = 0; i < line.Count && i < 6; i += attackerMovesOnly ? 2 : 1)
            if (line[i].IsCapture && line[i].To == sq) return true;
        return false;
    }

    /// <summary>The most valuable of his pieces the opponent captures in the first few moves of the line.</summary>
    private static (PieceType, int) FirstLoss(Position after, IReadOnlyList<Move> line, int plies = 6)
    {
        var p = after.Clone();
        var best = (PieceType.None, -1);
        for (int i = 0; i < line.Count && i < plies; i++)
        {
            if (!p.IsLegal(line[i])) break;
            if (i % 2 == 0 && line[i].IsCapture && !line[i].IsEnPassant)
            {
                var t = p[line[i].To].Type();
                if (Board.Value(t) > Board.Value(best.Item1)) best = (t, line[i].To);
            }
            p.MakeMove(line[i]);
        }
        return best;
    }
}
