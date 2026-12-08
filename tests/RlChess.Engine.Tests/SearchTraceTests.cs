using System.Text.Json;
using RlChess.Engine.Players;
using RlChess.Players.Bots.Minimax;

namespace RlChess.Engine.Tests;

public class SearchTraceTests
{
    private static readonly string[] Fens =
    [
        Position.StartFen,
        "r1bqkbnr/pppp1ppp/2n5/4p3/2B1P3/5N2/PPPP1PPP/RNBQK2R b KQkq - 3 3",
        "6k1/5ppp/8/8/8/8/5PPP/R5K1 w - - 0 1",            // back-rank mate in 1
        "r2qkb1r/ppp2ppp/2n5/3np3/2B5/5N2/PPPP1PPP/RNBQ1RK1 w kq - 0 7",
    ];

    [Fact]
    public void RecorderDoesNotChangeScores()
    {
        foreach (var fen in Fens)
        {
            var plain = new MinimaxPlayer(3);
            int expected = plain.Minimax(Position.FromFen(fen), 3, int.MinValue, int.MaxValue);

            var recorded = new MinimaxPlayer(3) { Recorder = new SearchTrace() };
            recorded.Recorder.Begin(Position.FromFen(fen));
            Assert.Equal(expected, recorded.Minimax(Position.FromFen(fen), 3, int.MinValue, int.MaxValue));
        }
    }

    [Fact]
    public void TraceIsConsistent()
    {
        foreach (var fen in Fens)
        {
            var trace = new SearchTrace();
            var bot = new MinimaxPlayer(3) { Recorder = trace };
            var pos = Position.FromFen(fen);
            var move = bot.ChooseMove(pos);
            Assert.Equal(fen, pos.ToFen()); // the bot's position is put back

            var nodes = trace.Nodes;
            Assert.Equal(move, trace.Chosen);
            Assert.Equal(pos.GetLegalMoves().Count, nodes[0].Children.Count);
            Assert.Equal(nodes.Count, nodes[0].Size);

            int best = nodes[0].Children.Select(c => nodes[c].Score!.Value)
                .Aggregate((a, b) => pos.SideToMove == Color.White ? Math.Max(a, b) : Math.Min(a, b));
            Assert.Equal(best, nodes[0].Score);

            int pruned = 0;
            foreach (var n in nodes.Skip(1))
            {
                Assert.NotNull(n.Score);
                Assert.True(n.LeaveSeq > n.EnterSeq);
                if (n.Skipped is { } s)
                {
                    pruned += s.Count;
                    Assert.True(n.CutSeq > n.EnterSeq && n.CutSeq < n.LeaveSeq);
                }
                if (n.Children.Count > 0)
                {
                    // White to move in a node at an odd ply when White moved first, and so on.
                    bool whiteToMove = (n.Ply % 2 == 0) == (pos.SideToMove == Color.White);
                    var scores = n.Children.Select(c => nodes[c].Score!.Value);
                    Assert.Equal(whiteToMove ? scores.Max() : scores.Min(), n.Score);
                }
            }
            Assert.Equal(pruned, trace.Pruned);

            using var doc = JsonDocument.Parse(trace.ToJson("minimax", 3, 1));
            Assert.Equal(nodes.Count, doc.RootElement.GetProperty("nodes").GetArrayLength());
        }
    }

    [Fact]
    public void SmallJsonKeepsTheExpectedLine()
    {
        var trace = new SearchTrace();
        new MinimaxPlayer(3) { Recorder = trace }.ChooseMove(Position.FromFen(Fens[1]));
        using var doc = JsonDocument.Parse(trace.ToJson("minimax", 3, 1, maxNodes: 30));
        var nodes = doc.RootElement.GetProperty("nodes").EnumerateArray().ToList();
        Assert.True(nodes.Count < 40);
        // Every parent comes before its children, and some position 3 moves deep (the end of the line) is there.
        var ply = new List<int>();
        foreach (var n in nodes)
        {
            int parent = n[0].GetInt32();
            Assert.True(parent < ply.Count);
            ply.Add(parent < 0 ? 0 : ply[parent] + 1);
        }
        Assert.Contains(3, ply);
    }

    [Fact]
    public void FindsMateInOne()
    {
        var trace = new SearchTrace();
        var bot = new MinimaxPlayer(2) { Recorder = trace };
        var move = bot.ChooseMove(Position.FromFen(Fens[2]));
        Assert.Equal("a1a8", move.ToUci());
        Assert.Equal(100_000, trace.Nodes[0].Score);
    }

    [Fact]
    public void StopsWhenTooBig()
    {
        var bot = new MinimaxPlayer(4) { Recorder = new SearchTrace(maxNodes: 1000) };
        Assert.Throws<SearchTooBigException>(() => bot.ChooseMove(new Position()));
    }
}
