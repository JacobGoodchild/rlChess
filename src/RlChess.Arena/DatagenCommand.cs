using System.Diagnostics;
using RlChess.Engine;

/// <summary>
/// "datagen": makes training data for a learning bot. Stockfish plays itself from varied openings
/// (a balanced opening, then a few random moves); every position is labelled with Stockfish's score
/// and best move, and later with how the game ended. Output: CSV <c>fen,score,best,result</c>
/// (see <see cref="TrainingSample"/>). Nothing in rlChess uses the data by itself: it's there for you.
/// </summary>
static class DatagenCommand
{
    public static int Run(string[] args)
    {
        long target = 100_000;
        int nodes = 5000, randomPlies = 4, skipPlies = 8, threads = Environment.ProcessorCount, seed = Environment.TickCount;
        bool quietOnly = true;
        string outPath = "training-data.csv";
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--positions": target = long.Parse(Next()); break;
                case "--out": outPath = Next(); break;
                case "--nodes": nodes = Math.Max(100, int.Parse(Next())); break;
                case "--random-plies": randomPlies = Math.Max(0, int.Parse(Next())); break;
                case "--skip-plies": skipPlies = Math.Max(0, int.Parse(Next())); break;
                case "--all": quietOnly = false; break;
                case "--seed": seed = int.Parse(Next()); break;
                case "--threads": var t = Next(); threads = t == "all" ? Environment.ProcessorCount : Math.Max(1, int.Parse(t)); break;
                default: Console.Error.WriteLine($"Unknown datagen option '{args[i]}'."); return 1;
            }
        }
        var path = StockfishProcess.Find() ?? throw new StockfishMissingException();
        var openings = SprtCommand.LoadOpenings(null);
        Console.WriteLine($"Datagen: {target:N0} positions, Stockfish at {nodes:N0} nodes per move, {threads} thread(s), " +
                          $"{(quietOnly ? "quiet positions only (no checks, best move not a capture)" : "all positions")} -> {outPath}");

        using var writer = new StreamWriter(outPath, append: File.Exists(outPath));
        if (writer.BaseStream.Length == 0) writer.WriteLine(TrainingSet.CsvHeader);
        long written = 0, gamesDone = 0;
        var gate = new object();
        var sw = Stopwatch.StartNew();
        var lastPrint = TimeSpan.Zero;

        void Worker(int index)
        {
            var rng = new Random(seed + index * 7919);
            using var sf = new UciEngine(path);
            while (Interlocked.Read(ref written) < target)
            {
                var rows = PlayOneGame(sf, rng, openings, nodes, randomPlies, skipPlies, quietOnly);
                lock (gate)
                {
                    foreach (var r in rows)
                    {
                        if (written >= target) break;
                        writer.WriteLine(TrainingSet.ToCsvLine(r));
                        written++;
                    }
                    gamesDone++;
                    if (sw.Elapsed - lastPrint > TimeSpan.FromSeconds(10))
                    {
                        lastPrint = sw.Elapsed;
                        Console.WriteLine($"  {written:N0} positions from {gamesDone:N0} games ({written / sw.Elapsed.TotalSeconds:N0}/s)");
                    }
                }
            }
        }

        var workers = Enumerable.Range(0, threads).Select(i => new Thread(() => Worker(i)) { IsBackground = true }).ToList();
        workers.ForEach(w => w.Start());
        workers.ForEach(w => w.Join());
        Console.WriteLine($"Done: {written:N0} positions from {gamesDone:N0} games in {sw.Elapsed.TotalMinutes:0.0} min -> {Path.GetFullPath(outPath)}");
        return 0;
    }

    private static List<TrainingSample> PlayOneGame(UciEngine sf, Random rng, List<(string Fen, string Name)> openings,
        int nodes, int randomPlies, int skipPlies, bool quietOnly)
    {
        var position = Position.FromFen(openings[rng.Next(openings.Count)].Fen);
        // A few random moves for variety (stop if the game would end).
        for (int i = 0; i < randomPlies; i++)
        {
            var legal = position.GetLegalMoves();
            if (legal.Count == 0) break;
            position.MakeMove(legal[rng.Next(legal.Count)]);
            if (!position.HasLegalMoves()) return [];
        }
        sf.NewGame();
        var pending = new List<(string Fen, int Score, string Best)>();
        double? result = null;
        int ply = 0, bigScoreRun = 0, drawishRun = 0;
        while (result is null)
        {
            var r = position.GetResult();
            if (r.IsOver)
            {
                result = r.Outcome switch { GameOutcome.WhiteWins => 1, GameOutcome.BlackWins => 0, _ => 0.5 };
                break;
            }
            var (scoreStm, best) = sf.Search(position.ToFen(), nodes);
            if (best is null || !Notation.TryParseUci(position, best, out var move)) break;
            int whiteScore = position.SideToMove == Color.White ? scoreStm : -scoreStm;

            bool keep = ply >= skipPlies && (!quietOnly || (!position.IsInCheck && !move.IsCapture && !move.IsPromotion));
            if (keep && Math.Abs(whiteScore) < TrainingSet.MateScore - 1000) pending.Add((position.ToFen(), whiteScore, best));

            // Adjudicate so games don't drag on: a clearly won position for 6 plies, or dead level for 20 late on.
            bigScoreRun = Math.Abs(whiteScore) >= 1500 ? bigScoreRun + 1 : 0;
            drawishRun = ply >= 80 && Math.Abs(whiteScore) <= 10 ? drawishRun + 1 : 0;
            if (bigScoreRun >= 6) { result = whiteScore > 0 ? 1 : 0; break; }
            if (drawishRun >= 20 || ply >= 400) { result = 0.5; break; }

            position.MakeMove(move);
            ply++;
        }
        if (result is not double res) return [];
        return pending.Select(p => new TrainingSample(p.Fen, p.Score, p.Best, res)).ToList();
    }
}

/// <summary>A plain full-strength Stockfish for labelling positions: score (side to move, centipawns) and best move.</summary>
sealed class UciEngine : IDisposable
{
    private readonly Process _p;
    public UciEngine(string path)
    {
        _p = Process.Start(new ProcessStartInfo(path) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
        Send("uci"); Wait("uciok");
        Send("setoption name Threads value 1");
        Send("setoption name Hash value 16");
        Send("isready"); Wait("readyok");
    }

    public void NewGame() { Send("ucinewgame"); Send("isready"); Wait("readyok"); }

    public (int Score, string? Best) Search(string fen, int nodes)
    {
        Send($"position fen {fen}");
        Send($"go nodes {nodes}");
        int score = 0;
        string? line;
        while ((line = _p.StandardOutput.ReadLine()) is not null)
        {
            if (line.StartsWith("info ") && line.Contains(" score ") && !line.Contains("bound"))
            {
                var t = line.Split(' ');
                int i = Array.IndexOf(t, "score");
                int v = int.Parse(t[i + 2]);
                score = t[i + 1] == "mate" ? (v > 0 ? TrainingSet.MateScore - v : -TrainingSet.MateScore - v) : v;
            }
            else if (line.StartsWith("bestmove"))
            {
                var best = line.Split(' ')[1];
                return (score, best == "(none)" ? null : best);
            }
        }
        throw new InvalidOperationException("Stockfish stopped unexpectedly.");
    }

    private void Send(string c) { _p.StandardInput.WriteLine(c); _p.StandardInput.Flush(); }
    private void Wait(string token)
    {
        string? line;
        while ((line = _p.StandardOutput.ReadLine()) is not null) if (line.StartsWith(token)) return;
        throw new InvalidOperationException("Stockfish stopped unexpectedly.");
    }

    public void Dispose()
    {
        try { Send("quit"); if (!_p.WaitForExit(1000)) _p.Kill(); } catch (Exception) { }
        _p.Dispose();
    }
}
