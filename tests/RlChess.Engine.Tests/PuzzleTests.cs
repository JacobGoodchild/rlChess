namespace RlChess.Engine.Tests;

public class PuzzleTests
{
    // Real lichess puzzle 00QOp: Black's queen takes on e1 (setup), White... no: White plays Rh1-e1 first.
    private const string Line = "00QOp\t4r3/pp2rkp1/2p5/P2p2pP/R4bP1/2NQ4/1PP2P2/3Kq2R w - - 3 25\th1e1 e7e1\t411\tmate mateIn1 middlegame";

    [Fact]
    public void ParsesAndSetsUp()
    {
        var p = Puzzle.Parse(Line)!;
        Assert.Equal("00QOp", p.Id);
        Assert.Equal(411, p.Rating);
        Assert.Equal(Color.Black, p.Solver);
        Assert.Equal(1, p.SolverMoves);
        Assert.Equal(Color.Black, p.Start().SideToMove);
        Assert.Equal("Mate in 1", Puzzle.ThemeName("mateIn1"));
        Assert.Equal("Pillsburys mate", Puzzle.ThemeName("pillsburysMate"));
    }

    [Fact]
    public void RightMoveSolvesWrongMoveFails()
    {
        var p = Puzzle.Parse(Line)!;
        var a = new PuzzleAttempt(p);
        Assert.False(a.IsRight(Notation.ParseUci(a.Position, "e7e6")));
        Assert.Equal(PuzzleAttempt.Verdict.Solved, a.Play(Notation.ParseUci(a.Position, "e7e1")).Verdict);
        Assert.True(a.Solved);

        var b = new PuzzleAttempt(p);
        Assert.Equal(PuzzleAttempt.Verdict.Wrong, b.Play(Notation.ParseUci(b.Position, "e7e6")).Verdict);
        Assert.True(b.Failed);
    }

    [Fact]
    public void LongerPuzzlePlaysTheReplies()
    {
        // Made-up two-mover: Black's king steps to f8 (setup); White plays Ra7, Black goes back, Ra8 mates.
        var p = new Puzzle("t", "6k1/5ppp/8/8/8/8/5PPP/R5K1 b - - 0 1", ["g8f8", "a1a7", "f8g8", "a7a8"], 900, []);
        Assert.Equal(Color.White, p.Solver);
        Assert.Equal(2, p.SolverMoves);
        var a = new PuzzleAttempt(p);
        Assert.Equal(PuzzleAttempt.Verdict.Wrong, a.Play(Notation.ParseUci(a.Position, "a1a8")).Verdict); // check, but not mate
        var c = new PuzzleAttempt(p);
        var (v, reply) = c.Play(Notation.ParseUci(c.Position, "a1a7"));
        Assert.Equal(PuzzleAttempt.Verdict.Correct, v);
        Assert.Equal("f8g8", reply!.Value.ToUci());
        Assert.Equal(PuzzleAttempt.Verdict.Solved, c.Play(Notation.ParseUci(c.Position, "a7a8")).Verdict);
        Assert.True(PuzzleAttempt.Try(p, new FixedPlayer()) == false);
    }

    private sealed class FixedPlayer : Players.IPlayer
    {
        public string Name => "first move";
        public Move ChooseMove(Position position) => position.GetLegalMoves()[0];
    }

    [Fact]
    public void RatingGoesUpMoreForHarderPuzzles()
    {
        double easy = PuzzleRating.Update(1500, 30, 1000, true) - 1500;
        double hard = PuzzleRating.Update(1500, 30, 2000, true) - 1500;
        Assert.True(hard > easy && easy > 0);
        Assert.True(PuzzleRating.Update(1500, 30, 1000, false) < 1500);
    }

    [Fact]
    public void EstimateFindsTheFiftyPercentPoint()
    {
        // Solves everything below 1500, nothing above: rating should land near 1500.
        var results = Enumerable.Range(0, 200).Select(i => (PuzzleRating: 500 + i * 10, Solved: 500 + i * 10 < 1500)).ToList();
        var (r, m) = PuzzleRating.Estimate(results);
        Assert.InRange(r, 1400, 1600);
        Assert.True(m < 200);
    }
}
