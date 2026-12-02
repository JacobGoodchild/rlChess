using System.Collections.Concurrent;
using System.Diagnostics;
using RlChess.Engine;
using RlChess.Engine.Players;
using RlChess.Players;
using ChessGame = RlChess.Engine.Game;

/// <summary>
/// "mine-puzzles": turns your bots' missed chances into puzzles. Your bots play each other (and
/// Random) from balanced openings; Stockfish then looks at every position where one of your bots
/// was to move and had exactly one clearly winning move but played something else. Those become
/// puzzles on the website (Puzzles → "Your bots' misses"), saved to wwwroot/bot-puzzles.tsv.
/// </summary>
static class MinePuzzlesCommand
{
    public static int Run(string[] args)
    {
        int games = 120, depth = 12, threads = Environment.ProcessorCount, max = 400, seed = 1;
        string? outPath = null, botsArg = null;
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--games": games = Math.Max(1, int.Parse(Next())); break;
                case "--depth": depth = Math.Max(6, int.Parse(Next())); break;
                case "--max": max = Math.Max(1, int.Parse(Next())); break;
                case "--bots": botsArg = Next(); break;
                case "--out": outPath = Next(); break;
                case "--seed": seed = int.Parse(Next()); break;
                case "--threads": var t = Next(); threads = t == "all" ? Environment.ProcessorCount : Math.Max(1, int.Parse(t)); break;
                default: Console.Error.WriteLine($"Unknown mine-puzzles option '{args[i]}'."); return 1;
            }
        }
        var sfPath = StockfishProcess.Find() ?? throw new StockfishMissingException();
        var bots = (botsArg?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    ?? PlayerRegistry.OwnBots.Where(e => e.Id != "random" && e.Version is null).Select(e => e.Spec(null))).ToList();
        var opponents = PlayerRegistry.OwnBots.Select(e => e.Spec(null)).ToList();
        var openings = SprtCommand.LoadOpenings(null);
        Console.WriteLine($"Mining puzzles: {games} games of [{string.Join(", ", bots)}] vs your bots and Random, Stockfish depth {depth}, {threads} thread(s).");

        var found = new ConcurrentDictionary<string, Puzzle>();
        int done = 0;
        var sw = Stopwatch.StartNew();
        Parallel.For(0, games, new ParallelOptions { MaxDegreeOfParallelism = threads },
            () => new StockfishAnalysis(sfPath),
            (g, state, sf) =>
            {
                if (found.Count >= max) { state.Stop(); return sf; }
                var rng = new Random(seed * 100_003 + g);
                string botSpec = bots[g % bots.Count], oppSpec = opponents[rng.Next(opponents.Count)];
                PlayerRegistry.TryParse(botSpec, out var be, out var bl, out _);
                PlayerRegistry.TryParse(oppSpec, out var oe, out var ol, out _);
                bool botWhite = rng.Next(2) == 0;
                IPlayer bot = be.CreatePlayer(bl), opp = oe.CreatePlayer(ol);
                ChessGame game;
                try { game = MatchRunner.PlayGame(botWhite ? bot : opp, botWhite ? opp : bot, openings[rng.Next(openings.Count)].Fen, 300); }
                finally { Shared.Dispose(bot); Shared.Dispose(opp); }
                var botColor = botWhite ? Color.White : Color.Black;
                string botName = be.Label(bl), oppName = oe.Label(ol);
                for (int ply = 1; ply < game.Moves.Count; ply++)
                {
                    var pos = game.PositionAt(ply);
                    if (pos.SideToMove != botColor) continue;
                    string played = Notation.ToSan(pos, game.Moves[ply]);
                    var puzzle = PuzzleMiner.TryAt(game, ply, sf, new AnalysisLimit(Depth: depth),
                        $"{botName} played {played} here (against {oppName}).").GetAwaiter().GetResult();
                    if (puzzle is not null) { found.TryAdd(puzzle.Id, puzzle); ply++; } // skip the follow-up position
                }
                int n = Interlocked.Increment(ref done);
                if (n % 10 == 0) Console.WriteLine($"  {n}/{games} games, {found.Count} puzzles");
                return sf;
            },
            sf => sf.Dispose());

        outPath ??= Directory.Exists(Path.Combine("src", "RlChess.Web", "wwwroot"))
            ? Path.Combine("src", "RlChess.Web", "wwwroot", "bot-puzzles.tsv") : "bot-puzzles.tsv";
        var list = found.Values.OrderBy(p => p.Id).Take(max).ToList();
        File.WriteAllLines(outPath, list.Select(PuzzleMiner.ToTsv));
        var byBot = list.GroupBy(p => p.Note!.Split(" played ")[0]).Select(g => $"{g.Key}: {g.Count()}");
        Console.WriteLine($"Found {list.Count} puzzles in {sw.Elapsed.TotalMinutes:0.0} min ({string.Join(", ", byBot)}). Saved to {Path.GetFullPath(outPath)}");
        return 0;
    }
}
