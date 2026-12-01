using System.Diagnostics;
using RlChess.Engine;

/// <summary>
/// The installed Stockfish at full strength as an analysis engine (for --review): scores each
/// position to a fixed depth, with its two best lines (so "only moves" can be spotted).
/// </summary>
sealed class StockfishAnalysis : IAnalysisEngine, IDisposable
{
    private readonly Process _process;
    public string Name => "Stockfish";

    public StockfishAnalysis(string path)
    {
        _process = Process.Start(new ProcessStartInfo(path)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
        })!;
        Send("uci"); WaitFor("uciok");
        Send("setoption name Threads value 1");
        Send("setoption name MultiPV value 2");
        Send("isready"); WaitFor("readyok");
    }

    public Task<PositionEval> AnalyseAsync(Position position, AnalysisLimit limit, Action<PositionEval>? progress, CancellationToken cancellationToken)
    {
        if (PlayerAnalysis.Finished(position) is { } done) return Task.FromResult(done);
        Send($"position fen {position.ToFen()}");
        Send(limit.Depth is int d ? $"go depth {d}" : $"go movetime {(int)(limit.Time ?? TimeSpan.FromMilliseconds(300)).TotalMilliseconds}");
        EvalScore? best = null, second = null;
        Move? first = null;
        string? line;
        while ((line = _process.StandardOutput.ReadLine()) is not null)
        {
            if (line.StartsWith("info ") && line.Contains(" pv ") && !line.Contains("bound"))
            {
                var t = line.Split(' ');
                int multipv = 1;
                EvalScore? score = null;
                Move? pvFirst = null;
                for (int i = 1; i < t.Length; i++)
                {
                    if (t[i] == "multipv") multipv = int.Parse(t[++i]);
                    else if (t[i] == "score") { int v = int.Parse(t[i + 2]); score = t[i + 1] == "mate" ? EvalScore.MateIn(v) : EvalScore.FromCentipawns(v); i += 2; }
                    else if (t[i] == "pv") { if (Notation.TryParseUci(position, t[i + 1], out var m)) pvFirst = m; break; }
                }
                if (multipv == 1) { best = score; first = pvFirst; second = null; }
                else if (multipv == 2) second = score;
            }
            else if (line.StartsWith("bestmove"))
            {
                if (StockfishStrength.TryParseBestMove(line, position, out var bm)) first = bm;
                return Task.FromResult(new PositionEval(best ?? EvalScore.FromCentipawns(0), first, second));
            }
        }
        throw new InvalidOperationException("Stockfish stopped unexpectedly.");
    }

    private void Send(string c) { _process.StandardInput.WriteLine(c); _process.StandardInput.Flush(); }

    private void WaitFor(string token)
    {
        string? line;
        while ((line = _process.StandardOutput.ReadLine()) is not null) if (line.StartsWith(token)) return;
        throw new InvalidOperationException("Stockfish stopped unexpectedly.");
    }

    public void Dispose()
    {
        try { Send("quit"); if (!_process.WaitForExit(1000)) _process.Kill(); } catch (Exception) { }
        _process.Dispose();
    }
}

/// <summary>--review: reviews a bot's games with Stockfish and prints its worst moves.</summary>
static class ReviewPrinter
{
    private static string Plural(MoveLabel l) => l switch
    {
        MoveLabel.Miss => "misses", MoveLabel.Inaccuracy => "inaccuracies", _ => l.ToString().ToLowerInvariant() + "s",
    };

    /// <param name="games">The match's games: (game number, game, the bot's colour in it).</param>
    public static void Print(string botName, IReadOnlyList<(int Number, RlChess.Engine.Game Game, Color Bot)> games, int maxGames, int threads)
    {
        var path = StockfishProcess.Find() ?? throw new StockfishMissingException();
        // Look at losses first, then draws, then wins: that's where the mistakes that matter are.
        var chosen = games
            .OrderBy(g => MatchStats.ScoreFor(g.Game.Result, g.Bot == Color.White))
            .Take(maxGames)
            .ToList();
        Console.WriteLine();
        Console.WriteLine($"Where did {botName} go wrong? Reviewing {chosen.Count} game(s) with Stockfish (losses first)...");
        var reviews = new GameReviewResult[chosen.Count];
        var limit = new AnalysisLimit(Depth: 12, Lines: 2);
        Parallel.For(0, chosen.Count, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
        {
            using var sf = new StockfishAnalysis(path);
            reviews[i] = GameReviewer.Run(chosen[i].Game, sf, limit, null, (_, _) => { }, default).GetAwaiter().GetResult();
        });
        var (counts, accuracy) = BotMistakes.Summary(chosen.Select((g, i) => (g.Bot, reviews[i])));
        Console.WriteLine($"  Average accuracy {accuracy:0.0}% · " + string.Join(" · ",
            new[] { MoveLabel.Blunder, MoveLabel.Mistake, MoveLabel.Miss, MoveLabel.Inaccuracy }.Select(l => $"{counts.GetValueOrDefault(l)} {Plural(l)}")));
        var worst = BotMistakes.Find(chosen.Select((g, i) => (g.Number, g.Game, g.Bot, reviews[i])), max: 12);
        if (worst.Count == 0) { Console.WriteLine("  No inaccuracies or worse. Impressive!"); return; }
        Console.WriteLine("  Worst moves:");
        foreach (var m in worst)
            Console.WriteLine($"    game {m.GameNumber,-3} {m.MoveText,-6} {m.Played,-7} {m.Label,-10} gave away {m.Loss,3:0}% winning chances" +
                (m.Better is null ? "" : $"   (better: {m.Better})"));
        Console.WriteLine("  Use --pgn to save the games, then load one on the website to look at these positions.");
    }
}
