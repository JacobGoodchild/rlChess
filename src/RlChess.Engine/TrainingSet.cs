using System.Globalization;

namespace RlChess.Engine;

/// <summary>
/// One labelled position from the Arena's <c>datagen</c> command: what Stockfish thought of it and how
/// the game from there ended. Ready-made data for a learning bot; nothing in rlChess uses it by itself.
/// </summary>
/// <param name="Fen">The position.</param>
/// <param name="Score">Stockfish's evaluation in centipawns from <b>White's</b> point of view
/// (+100 ≈ White a pawn up). Mates are given as ±<see cref="TrainingSet.MateScore"/> minus the moves to mate.</param>
/// <param name="BestMove">Stockfish's best move, in UCI form (e.g. <c>e2e4</c>).</param>
/// <param name="Result">How the game ended, from White's point of view: 1 = White won, 0.5 = draw, 0 = Black won.</param>
public sealed record TrainingSample(string Fen, int Score, string BestMove, double Result)
{
    public Position ToPosition() => Position.FromFen(Fen);

    /// <summary>
    /// Stockfish's score turned into White's expected result, 0 to 1 (the usual logistic curve:
    /// +400 centipawns ≈ 0.91). A common training target, often mixed with <see cref="Result"/>.
    /// </summary>
    public double ScoreAsWinChance(double scale = 400) => 1 / (1 + Math.Pow(10, -Score / scale));

    /// <summary>The same values from the side to move's point of view (handy when a network always "plays White").</summary>
    public (int Score, double Result) ForSideToMove()
    {
        bool white = Fen.Split(' ')[1] == "w";
        return white ? (Score, Result) : (-Score, 1 - Result);
    }
}

/// <summary>
/// Reads and writes training data files: CSV with the header <c>fen,score,best,result</c>
/// (see <see cref="TrainingSample"/>), plus <see cref="Planes"/> to turn a position into numbers.
/// </summary>
public static class TrainingSet
{
    public const string CsvHeader = "fen,score,best,result";
    public const int MateScore = 32000;

    public static string ToCsvLine(TrainingSample s) =>
        string.Create(CultureInfo.InvariantCulture, $"{s.Fen},{s.Score},{s.BestMove},{s.Result:0.#}");

    /// <summary>Reads samples one at a time (files can be bigger than memory). Bad lines are skipped.</summary>
    public static IEnumerable<TrainingSample> Read(string path)
    {
        foreach (var line in File.ReadLines(path))
            if (TryParse(line, out var s)) yield return s;
    }

    public static bool TryParse(string line, out TrainingSample sample)
    {
        sample = null!;
        var p = line.Split(',');
        if (p.Length < 4 || p[0] == "fen") return false;
        if (!int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var score)) return false;
        if (!double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var result)) return false;
        sample = new TrainingSample(p[0], score, p[2], result);
        return true;
    }

    /// <summary>
    /// The position as 768 numbers (0 or 1): 12 "planes" of 64 squares, one plane per piece kind,
    /// in the order White pawn, knight, bishop, rook, queen, king, then the same for Black; square a1 = 0.
    /// This is the simplest input for a neural network. With <paramref name="sideToMoveView"/>, the board is
    /// flipped when Black is to move so "our" pieces are always the first six planes, moving up the board.
    /// </summary>
    public static float[] Planes(Position position, bool sideToMoveView = false)
    {
        var planes = new float[768];
        bool flip = sideToMoveView && position.SideToMove == Color.Black;
        for (int sq = 0; sq < 64; sq++)
        {
            var piece = position[sq];
            if (piece == Piece.None) continue;
            int colour = (int)piece.Color(), type = (int)piece.Type() - 1;
            int square = sq;
            if (flip) { colour ^= 1; square ^= 56; } // mirror ranks
            planes[(colour * 6 + type) * 64 + square] = 1;
        }
        return planes;
    }
}
