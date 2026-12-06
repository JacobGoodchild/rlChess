using RlChess.Engine.Coach;

namespace RlChess.Engine.Tests;

/// <summary>
/// The Coach's detectors on hand-picked positions. Every line given here is what Stockfish 16 actually
/// plays at depth 16 from that position (checked when the tests were written), trimmed to the first few moves.
/// </summary>
public class CoachDetectorTests
{
    /// <summary>An engine verdict: score for the side to move, then its line in UCI.</summary>
    private static PositionEval Eval(Position p, int cp, string line, int? secondCp = null, int? mate = null)
    {
        var moves = new List<Move>();
        var walk = p.Clone();
        foreach (var u in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Notation.ParseUci(walk, u);
            moves.Add(m);
            walk.MakeMove(m);
        }
        var score = mate is int n ? EvalScore.MateIn(n) : EvalScore.FromCentipawns(cp);
        return new PositionEval(score, moves.Count > 0 ? moves[0] : null, secondCp is int s ? EvalScore.FromCentipawns(s) : null) { Line = moves };
    }

    private static Detection Run(string fen, string played, int cpBefore, string lineBefore, int cpAfter, string lineAfter,
        int? secondBefore = null, int? mateAfter = null)
    {
        var before = Position.FromFen(fen);
        var move = Notation.ParseUci(before, played);
        var after = before.Clone();
        after.MakeMove(move);
        return Detector.Classify(before, move, Eval(before, cpBefore, lineBefore, secondBefore), Eval(after, cpAfter, lineAfter, mate: mateAfter));
    }

    [Fact]
    public void HungPiece_KnightMovedWhereAPawnTakesIt()
    {
        // Ne5?? walks into ...dxe5.
        var d = Run("4k3/ppp5/3p4/8/8/3N4/PPP5/4K3 w - - 0 1", "d3e5", 0, "e1e2", 345, "d6e5 e1e2 e8d7");
        Assert.Equal(Leak.HungPiece, d.Cause);
        Assert.Equal(PieceType.Knight, d.PieceLost);
        Assert.Equal(Square.Parse("e5"), d.Square);
    }

    [Fact]
    public void NotHung_WhenTheTradeIsEven()
    {
        // Ne5 Nxe5 dxe5: an equal trade, nothing lost.
        var d = Run("4k3/ppp5/2n5/8/3P4/3N4/PPP5/4K3 w - - 0 1", "d3e5", 0, "e1e2", 0, "c6e5 d4e5 e8e7 e1e2");
        Assert.NotEqual(Leak.HungPiece, d.Cause);
        Assert.Equal(Leak.Endgame, d.Cause); // few pieces left: a quiet slip there counts as endgame technique
    }

    [Fact]
    public void MissedThreat_KnightWasAlreadyAttacked()
    {
        // The knight on e5 was already attacked by the d6 pawn; a3 ignores it.
        var d = Run("4k3/ppp5/3p4/4N3/8/8/PPP5/4K3 w - - 0 1", "a2a3", -300, "e5c4", 345, "d6e5 e1e2 e8d7");
        Assert.Equal(Leak.MissedThreat, d.Cause);
        Assert.Equal(PieceType.Knight, d.PieceLost);
        Assert.Equal("d6e5", d.Threat?.ToUci());
    }

    [Fact]
    public void MissedThreat_BackRankMateWasThreatened()
    {
        // ...Ra1# was already on: b5 does nothing about it.
        var d = Run("r5k1/5ppp/8/8/1P6/8/5PPP/6K1 w - - 0 1", "b4b5", -493, "f2f3", 0, "a8a1", mateAfter: 1);
        Assert.Equal(Leak.MissedThreat, d.Cause);
        Assert.Equal(Motif.BackRankMate, d.Motif);
    }

    [Fact]
    public void NoThreatLabel_WhenTheMoveMadeLuft()
    {
        // h3 gives the king a square: Stockfish's reply wins nothing and mates nobody.
        var d = Run("r5k1/5ppp/8/8/8/8/5PPP/6K1 w - - 0 1", "h2h3", -493, "f2f3", 590, "g7g5 g1h2 h7h5 h2g3 a8a1");
        Assert.Equal(Leak.Endgame, d.Cause); // not a threat: just a weaker move in an ending
    }

    [Fact]
    public void TacticAgainst_QueenWalksIntoAKnightFork()
    {
        // ...Qg7?? allows Nf5+ forking king and queen.
        var d = Run("8/pp2kq2/8/8/3N4/8/PB6/4K3 b - - 0 1", "f7g7", 598, "f7a2 b2a3", 473, "d4f5 e7d7 f5g7 d7c6");
        Assert.Equal(Leak.TacticAgainst, d.Cause);
        Assert.Equal(Motif.Fork, d.Motif);
        Assert.Equal(PieceType.Queen, d.PieceLost);
    }

    [Fact]
    public void MissedTactic_KnightForkOfKingAndRook()
    {
        // Nc7+ wins the rook (+4.87); the second-best move is −3.38. a3 misses it.
        var d = Run("r3k3/ppp5/8/1N6/8/8/PPP5/4K3 w - - 0 1", "a2a3", 487, "b5c7 e8d7 c7a8 d7c8", 338, "e8d7", secondBefore: -338);
        Assert.Equal(Leak.MissedTactic, d.Cause);
        Assert.Equal(Motif.Fork, d.Motif);
    }

    [Fact]
    public void MissedWin_EvenWhenAnotherMoveAlsoWon()
    {
        // Nc7+ wins the rook; suppose a second move was nearly as good. a3 still missed the win.
        var d = Run("r3k3/ppp5/8/1N6/8/8/PPP5/4K3 w - - 0 1", "a2a3", 487, "b5c7 e8d7 c7a8 d7c8", 338, "e8d7", secondBefore: 450);
        Assert.Equal(Leak.MissedTactic, d.Cause);
    }

    [Fact]
    public void NoMissedWin_WhenTheBetterMoveWinsNoMaterial()
    {
        // The better move is quiet (Kd2): a worse move is still a mistake, but not a missed win.
        var d = Run("r3k3/ppp5/8/1N6/8/8/PPP5/4K3 w - - 0 1", "a2a3", 100, "e1d2 e8d7", 150, "e8d7", secondBefore: 90);
        Assert.NotEqual(Leak.MissedTactic, d.Cause);
    }

    [Fact]
    public void LostMaterial_CheckDrivesTheKingAwayFromItsKnight()
    {
        // Kg2?? (−5.3 → −36): ...Ra2+ drives the king off the knight's defence, then ...Bxf3. No named pattern
        // (the knight is only "pinned" before the king moves, so it isn't called a pin).
        var d = Run("r5k1/5ppp/2b5/8/8/5NP1/5K1P/8 w - - 0 1", "f2g2", -532, "f3e5 a8a2", 3606, "a8a2 g2h3 c6f3 h3h4");
        Assert.Equal(Leak.LostMaterial, d.Cause);
        Assert.Equal(Motif.None, d.Motif);
        Assert.Equal(PieceType.Knight, d.PieceLost);
        Assert.Equal("lost-material", Leaks.Id(d.Cause));
    }

    [Fact]
    public void PinToTheQueen_MaterialGoesAfterAQuietMoveOrTwo()
    {
        // From a real game: Rc2?? (−1.7 → −4.4). ...Ba4 lines up on the rook and queen; after castling and ...Rfd8
        // the queen falls a few moves later. The first look stops at the quiet moves; the longer one sees it.
        const string fen = "rn3rk1/1p1b1ppp/p3pn2/q7/8/P1b1PN1P/R2NBPP1/2BQK2R w K - 4 14";
        const string line = "d7a4 e1g1 f8d8 d2c4 d8d1 e2d1 a5d8 c2c3 f6e4 c3c2 b8c6 c1b2 a4c2 d1c2";
        var d = Run(fen, "a2c2", -169, "a3a4", 439, line);
        // ...Ba4 pins the rook to the queen, and the material really goes: named as a pin.
        Assert.Equal(Leak.TacticAgainst, d.Cause);
        Assert.Equal(Motif.Pin, d.Motif);
    }

    [Fact]
    public void Pin_KnightPinnedToTheKing()
    {
        // From a real game: Nc4?? (−1.3 → −5.3) walks into ...Ba6, pinning the knight to the king on f1;
        // it is won many moves later.
        var d = Run("3r2k1/1b3pp1/1pn1p3/p1pn4/6N1/P3P2P/1P1N1PP1/R3BK2 w - - 2 24", "d2c4", -133, "f1g1", 446,
            "b7a6 b2b3 f7f5 g4h2 a5a4 f1g1 a4b3 c4d2 c5c4 d2b1");
        Assert.Equal(Leak.TacticAgainst, d.Cause);
        Assert.Equal(Motif.Pin, d.Motif);
        Assert.Equal(PieceType.Knight, d.PieceLost);
    }

    [Fact]
    public void Pin_NotWhenThePinnerCanBeTaken()
    {
        // ...Bb4 "pins" the knight on c3, but the pawn on a3 just takes the bishop.
        var p = Position.FromFen("rnbqkb1r/pppp1ppp/5n2/4p3/4P3/P1NP4/1PP2PPP/R1BQKBNR b KQkq - 0 4");
        Assert.Null(Tactics.NewPin(p, Notation.ParseUci(p, "f8b4")));
        var q = Position.FromFen("rnbqkb1r/pppp1ppp/5n2/4p3/4P3/2NP4/PPP2PPP/R1BQKBNR b KQkq - 0 4");
        Assert.NotNull(Tactics.NewPin(q, Notation.ParseUci(q, "f8b4")));
    }

    [Fact]
    public void LongerLook_NotTrustedWhenTheScoreDisagrees()
    {
        // The same line, but Stockfish says it's only a little worse: no material verdict from the long look.
        const string fen = "rn3rk1/1p1b1ppp/p3pn2/q7/8/P1b1PN1P/R2NBPP1/2BQK2R w K - 4 14";
        const string line = "d7a4 e1g1 f8d8 d2c4 d8d1 e2d1 a5d8 c2c3 f6e4 c3c2 b8c6 c1b2 a4c2 d1c2";
        var d = Run(fen, "a2c2", -169, "a3a4", 120, line);
        Assert.NotEqual(Leak.LostMaterial, d.Cause);
    }

    [Fact]
    public void Tactics_Pin_PawnWinsThePinnedKnight()
    {
        // The knight on e3 is pinned to the king by the rook on e8; ...f4 and ...fxe3 win it.
        var p = Position.FromFen("4r1k1/pp6/8/5p2/8/4N3/PP1P3P/4K3 b - - 0 1");
        Assert.Equal(Motif.Pin, Tactics.Find(p, Eval(p, 501, "f5f4 e1e2 f4e3 d2d4").Line, EvalScore.FromCentipawns(501)));
    }

    [Fact]
    public void Tactics_Skewer_RookChecksTheKingAndTakesTheRookBehind()
    {
        var p = Position.FromFen("3r4/pp6/8/8/3k4/8/PP6/R3K3 w - - 0 1");
        Assert.Equal(Motif.Skewer, Tactics.Find(p, Eval(p, 576, "a1d1 d4c4 d1d8 a7a5").Line, EvalScore.FromCentipawns(576)));
    }

    [Fact]
    public void Tactics_DiscoveredAttack_KnightMovesWithCheckAndTheBishopTakesTheQueen()
    {
        var p = Position.FromFen("7q/p3k3/8/8/3N4/8/PB6/4K3 w - - 0 1");
        Assert.Equal(Motif.DiscoveredAttack, Tactics.Find(p, Eval(p, 9, "d4f5 e7e6 b2h8 e6f5 e1d2").Line, EvalScore.FromCentipawns(9)));
    }

    [Fact]
    public void Tactics_NoMotif_WhenTheLineWinsNothing()
    {
        var p = Position.FromFen("4k3/ppp5/2n5/4N3/3P4/8/PPP5/4K3 b - - 0 1");
        Assert.Equal(Motif.None, Tactics.Find(p, Eval(p, 0, "c6e5 d4e5 e8e7 e1e2").Line, EvalScore.FromCentipawns(0)));
    }

    [Fact]
    public void BackRankMate_OnlyWhenTheKingIsBoxedIn()
    {
        var mated = Position.FromFen("6k1/5ppp/8/8/8/8/5PPP/r5K1 w - - 0 1");
        Assert.True(Tactics.IsBackRankMate(mated));
        var notMate = Position.FromFen("6k1/5ppp/8/8/8/7P/5PP1/r5K1 w - - 0 1");
        Assert.False(Tactics.IsBackRankMate(notMate));
    }

    [Fact]
    public void See_CountsExchangesOnOneSquare()
    {
        // Pawn takes an undefended knight: +3. Queen takes a pawn defended by a pawn: −8.
        var p = Position.FromFen("4k3/8/3p4/4N3/8/8/8/4K3 b - - 0 1");
        Assert.Equal(3, Board.See(p, Notation.ParseUci(p, "d6e5")));
        var q = Position.FromFen("4k3/2p5/3p4/8/8/8/3Q4/4K3 w - - 0 1");
        Assert.Equal(-8, Board.See(q, Notation.ParseUci(q, "d2d6")));
    }

    [Fact]
    public void GamePhase_FromMaterialAndMoveNumber()
    {
        Assert.Equal(GamePhase.Opening, Phases.Of(Position.FromFen(Position.StartFen)));
        Assert.Equal(GamePhase.Middlegame, Phases.Of(Position.FromFen("r1bq1rk1/pp3ppp/2n2n2/3p4/3P4/2N2N2/PP3PPP/R1BQ1RK1 w - - 0 15")));
        Assert.Equal(GamePhase.Endgame, Phases.Of(Position.FromFen("3r2k1/5ppp/8/8/8/8/5PPP/3R2K1 w - - 0 30")));
        // Queens off early with little left: endgame even before move 10.
        Assert.Equal(GamePhase.Endgame, Phases.Of(Position.FromFen("4k3/pppppppp/8/8/8/8/PPPPPPPP/R3K3 w - - 0 5")));
    }

    [Fact]
    public void LeakIdsAreStable()
    {
        Assert.Equal("hung-piece", Leaks.Id(Leak.HungPiece));
        Assert.Equal("missed-threat", Leaks.Id(Leak.MissedThreat));
        Assert.Equal("fork-against", Leaks.MotifId(Motif.Fork, against: true));
        Assert.Equal("back-rank-mate-missed", Leaks.MotifId(Motif.BackRankMate, against: false));
        foreach (var l in Enum.GetValues<Leak>().Where(l => l != Leak.None)) Assert.Equal(l, Leaks.FromId(Leaks.Id(l)));
    }

    [Fact]
    public void PawnRace_KingStepsOutOfTheSquare()
    {
        // Kd3 holds the draw (0.00); h3?? lets ...a3 run (−7.86): the king on e2 is outside the a-pawn's square.
        var d = Run("7k/8/8/8/p7/8/4K2P/8 w - - 0 1", "h2h3", 0, "e2d3 h8h7", 786, "a4a3 e2f3 a3a2");
        Assert.Equal(Leak.PawnRace, d.Cause);
        Assert.Equal(Square.Parse("a4"), d.Square);
    }

    [Fact]
    public void PawnRace_NotWhenTheKingStillCatchesIt()
    {
        var before = Position.FromFen("7k/8/8/8/p7/8/4K2P/8 w - - 0 1");
        var after = before.Clone();
        after.MakeMove(Notation.ParseUci(before, "e2d3"));
        Assert.Null(Detector.PawnRaceLost(before, after));
    }

    [Fact]
    public void MatingAttack_LongForcedMateAgainstHim()
    {
        // Engine verdict made up for the test (the rule only reads the score): after ...Rb2 Black is mated in 6.
        var d = Run("6k1/5ppp/8/8/8/1Q6/5PPP/1r1R2K1 b - - 0 1", "b1b2", -200, "b1d1 b3d1", 0, "b3b2 h7h5 b2e5", mateAfter: 6);
        Assert.Equal(Leak.MatingAttack, d.Cause);
    }

    [Fact]
    public void MissedChance_FromTheReviewLabel()
    {
        // A quiet position where nothing tactical happens: the cause comes from the "Miss" label.
        var before = Position.FromFen("r1bqkbnr/pppp1ppp/2n5/4p3/4P3/5N2/PPPP1PPP/RNBQKB1R w KQkq - 2 3");
        var played = Notation.ParseUci(before, "a2a3");
        var after = before.Clone(); after.MakeMove(played);
        var d = Detector.Classify(before, played, Eval(before, 300, "f1b5"), Eval(after, 0, "g8f6"), MoveLabel.Miss);
        Assert.Equal(Leak.MissedChance, d.Cause);
        var plain = Detector.Classify(before, played, Eval(before, 300, "f1b5"), Eval(after, 0, "g8f6"), MoveLabel.Mistake);
        Assert.Equal(Leak.OpeningSlip, plain.Cause); // move 3, no tactic: a quiet opening slip
    }

    [Fact]
    public void Endgame_QuietMistakeInAnEnding()
    {
        var before = Position.FromFen("6k1/3r1ppp/8/8/8/8/3R1PPP/6K1 w - - 0 30");
        var played = Notation.ParseUci(before, "h2h4");
        var after = before.Clone(); after.MakeMove(played);
        var d = Detector.Classify(before, played, Eval(before, 0, "g1f1"), Eval(after, 150, "g8f8"), MoveLabel.Mistake);
        Assert.Equal(Leak.Endgame, d.Cause);
    }
}

public class CoachLongLineTests
{
    [Fact]
    public void LongLineGain_SeesPastQuietMoves()
    {
        // Black to move: ...Ba4, quiet moves, then the queen on d1 is taken and the rook on c2 later.
        var p = Position.FromFen("rn3rk1/1p1b1ppp/p3pn2/q7/8/P1b1PN1P/2RNBPP1/2BQK2R b K - 5 14");
        var line = "d7a4 e1g1 f8d8 d2c4 d8d1 e2d1 a5d8 c2c3 f6e4 c3c2 b8c6 c1b2 a4c2 d1c2".Split(' ').Aggregate((p.Clone(), new List<Move>()), (acc, u) =>
        {
            var m = Notation.ParseUci(acc.Item1, u); acc.Item1.MakeMove(m); acc.Item2.Add(m); return acc;
        }).Item2;
        Assert.Equal(0, RlChess.Engine.Coach.Board.LineGain(p, line));
        Assert.True(RlChess.Engine.Coach.Board.LongLineGain(p, line) >= 2);
    }
}
