using System.Numerics;

namespace RlChess.Engine.Tests;

/// <summary>The bitboard helpers agree with the plain board, including after moves are made and undone.</summary>
public class BitboardTests
{
    [Fact]
    public void BitboardsMatchTheBoardThroughARandomGame()
    {
        var rng = new Random(7);
        for (int game = 0; game < 30; game++)
        {
            var p = new Position(PerftTests.Kiwipete);
            int plies = 0;
            while (plies < 120)
            {
                var moves = p.GetLegalMoves();
                if (moves.Count == 0) break;
                p.MakeMove(moves[rng.Next(moves.Count)]);
                plies++;
                Check(p);
            }
            while (plies-- > 0) { p.UndoMove(); }
            Check(p);
            Assert.Equal(PerftTests.Kiwipete, p.ToFen());
        }
    }

    private static void Check(Position p)
    {
        foreach (var piece in Enum.GetValues<Piece>())
        {
            if (piece == Piece.None) continue;
            ulong expected = 0;
            for (int sq = 0; sq < 64; sq++) if (p[sq] == piece) expected |= 1UL << sq;
            Assert.Equal(expected, p.PieceBitboard(piece));
            Assert.Equal(BitOperations.PopCount(expected), p.Count(piece));
        }
        Assert.Equal(p.ColorBitboard(Color.White) | p.ColorBitboard(Color.Black), p.Occupied);
        // Attackers agree with IsSquareAttacked.
        for (int sq = 0; sq < 64; sq++)
            foreach (var c in new[] { Color.White, Color.Black })
                Assert.Equal(p.IsSquareAttacked(sq, c), p.AttackersTo(sq, c) != 0);
        Assert.Equal(p.GetLegalMoves().Count > 0, p.HasLegalMoves());
    }

    [Fact]
    public void AttacksFromAKnightAndABlockedRook()
    {
        var p = new Position("4k3/8/8/8/3N4/8/3R4/4K3 w - - 0 1");
        Assert.Equal(8, BitOperations.PopCount(p.AttacksFrom(Square.Parse("d4"))));
        // Rook on d2: d1, d3, d4 (own knight, still "attacked"), a2..c2, e2..h2 = 3 + 7
        Assert.Equal(10, BitOperations.PopCount(p.AttacksFrom(Square.Parse("d2"))));
    }

    [Theory]
    [InlineData("7k/8/8/8/8/8/8/2K5 w - - 0 1", true)]
    [InlineData("7k/8/8/8/8/8/8/1NK5 w - - 0 1", true)]
    [InlineData("7k/8/8/8/8/8/3B4/1BK5 w - - 0 1", false)]  // b1 light, d2 dark
    [InlineData("7k/8/8/8/8/8/B7/1BK5 w - - 0 1", true)]    // a2 and b1 both light
    [InlineData("7k/8/8/8/8/8/1b6/1BK5 w - - 0 1", false)]  // one each side, different colours
    [InlineData("7k/8/8/8/8/8/P7/2K5 w - - 0 1", false)]
    public void InsufficientMaterial(string fen, bool expected) =>
        Assert.Equal(expected, new Position(fen).IsInsufficientMaterial);
}
