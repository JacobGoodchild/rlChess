namespace RlChess.Engine.Tests;

public class TrainingSetTests
{
    [Fact]
    public void CsvLinesRoundTrip()
    {
        var s = new TrainingSample(Position.StartFen, 35, "e2e4", 0.5);
        var line = TrainingSet.ToCsvLine(s);
        Assert.Equal("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1,35,e2e4,0.5", line);
        Assert.True(TrainingSet.TryParse(line, out var back));
        Assert.Equal(s, back);
        Assert.False(TrainingSet.TryParse(TrainingSet.CsvHeader, out _));
    }

    [Fact]
    public void SideToMoveViewFlipsScoreAndResult()
    {
        var s = new TrainingSample("4k3/8/8/8/8/8/8/4K2R b K - 0 1", 500, "e8d7", 1);
        Assert.Equal((-500, 0.0), s.ForSideToMove());
        Assert.InRange(s.ScoreAsWinChance(), 0.94, 0.95);
    }

    [Fact]
    public void PlanesMarkEachPieceOnce()
    {
        var p = new Position();
        var planes = TrainingSet.Planes(p);
        Assert.Equal(32, planes.Sum());
        Assert.Equal(1, planes[(0 * 6 + 5) * 64 + Square.E1]); // white king on e1
        Assert.Equal(1, planes[(1 * 6 + 0) * 64 + Square.Parse("a7")]); // black pawn a7

        // From Black's side, the start position looks exactly the same as from White's.
        p.MakeMove(Notation.ParseUci(p, "g1f3"));
        p.UndoMove();
        var black = new Position("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR b KQkq - 0 1");
        Assert.Equal(planes, TrainingSet.Planes(black, sideToMoveView: true));
    }
}
