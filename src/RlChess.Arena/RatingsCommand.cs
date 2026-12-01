using System.Diagnostics;
using RlChess.Engine;
using RlChess.Engine.Players;
using RlChess.Players;
using ChessGame = RlChess.Engine.Game;

/// <summary>
/// "ratings": every bot plays every other bot (both colours), then each gets a rating, with
/// Random fixed at <see cref="Ratings.RandomAnchor"/>. Prints a table and writes the ratings file the
/// website shows on its bot cards.
/// </summary>
static class RatingsCommand
{
    public static int Run(string[] args)
    {
        int gamesPerPair = 20, threads = Environment.ProcessorCount, maxPlies = 600;
        string? playersArg = null, outPath = null, stockfishArg = null;
        bool randomAnchor = false;
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--games": gamesPerPair = Math.Max(2, int.Parse(Next())); break;
                case "--players": playersArg = Next(); break;
                case "--stockfish": stockfishArg = Next(); break;
                case "--random-anchor": randomAnchor = true; break;
                case "--out": outPath = Next(); break;
                case "--threads": var t = Next(); threads = t == "all" ? Environment.ProcessorCount : Math.Max(1, int.Parse(t)); break;
                case "--max-plies": maxPlies = int.Parse(Next()); break;
                default: Console.Error.WriteLine($"Unknown ratings option '{args[i]}'."); return 1;
            }
        }
        if (gamesPerPair % 2 == 1) gamesPerPair++; // even, so both colours are played equally

        // Who plays: every registered bot at its default level, or the list given.
        var specs = playersArg is null
            ? PlayerRegistry.OwnBots.Select(e => e.Spec(null)).ToList()
            : playersArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var players = new List<(string Spec, PlayerRegistry.Entry Entry, int? Level, string Name)>();
        foreach (var spec in specs)
        {
            if (!PlayerRegistry.TryParse(spec, out var e, out var lvl, out var err)) { Console.Error.WriteLine(err); return 1; }
            string key = e.Spec(lvl);
            string name = e.Label(lvl);
            int copies = players.Count(p => p.Spec == key);
            if (copies > 0) name += $" #{copies + 1}"; // the same bot twice: a sanity check, both should get the same rating
            players.Add((key, e, lvl, name));
        }
        // Realistic by default: if Stockfish is installed, anchor to its weakest calibrated level (1320).
        if (stockfishArg is null && !randomAnchor)
        {
            if (StockfishProcess.Find() is not null)
            {
                stockfishArg = "1320";
                Console.WriteLine("Anchoring to Stockfish 1320 (installed), so ratings are on the engine scale. Use --random-anchor for the simpler Random = 200 scale.");
            }
            else
            {
                Console.WriteLine("Stockfish isn't installed, so ratings are relative to Random = 200 (a rough guess, not measured).");
                Console.WriteLine("Install it for realistic ratings:  sudo apt install stockfish");
            }
        }
        // Stockfish levels (--stockfish 1320,1500) join as players with fixed, calibrated ratings.
        foreach (var lvl in (stockfishArg ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var spec = $"{PlayerRegistry.StockfishId}:{lvl}";
            if (!PlayerRegistry.TryParse(spec, out var e, out var l, out var err)) { Console.Error.WriteLine(err); return 1; }
            if (players.All(p => p.Spec != e.Spec(l))) players.Add((e.Spec(l), e, l, e.Label(l)));
        }
        // Fixed ratings: calibrated Stockfish levels if there are any (then everything is on the engine scale);
        // otherwise Random at 200.
        var fixedRatings = new Dictionary<int, double>();
        for (int i = 0; i < players.Count; i++)
            if (players[i].Entry.KnownRating(players[i].Level) is double known) fixedRatings[i] = known;
        if (fixedRatings.Count == 0)
        {
            int random = players.FindIndex(p => p.Spec == "random");
            if (random < 0)
            {
                var r = PlayerRegistry.Find("random")!;
                players.Insert(0, ("random", r, null, r.Label(null)));
                random = 0;
            }
            fixedRatings[random] = Ratings.RandomAnchor;
        }
        if (players.Count < 2)
        {
            Console.Error.WriteLine("Only one bot to rate. Register your own bot first (see README), or try --players random,random as a check.");
            return 1;
        }

        // Every pairing, half the games with each colour.
        var schedule = new List<(int A, int B, bool AWhite)>();
        for (int a = 0; a < players.Count; a++)
            for (int b = a + 1; b < players.Count; b++)
                for (int g = 0; g < gamesPerPair; g++)
                    schedule.Add((a, b, g % 2 == 0));

        Console.WriteLine($"Ratings: {players.Count} players, {gamesPerPair} games per pairing, {schedule.Count} games in all, {threads} thread(s).");
        var results = new (int A, int B, double ScoreA)[schedule.Count];
        int done = 0;
        var sw = Stopwatch.StartNew();
        Parallel.For(0, schedule.Count, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
        {
            var (a, b, aWhite) = schedule[i];
            IPlayer pa = players[a].Entry.CreatePlayer(players[a].Level), pb = players[b].Entry.CreatePlayer(players[b].Level);
            ChessGame game;
            try { game = MatchRunner.PlayGame(aWhite ? pa : pb, aWhite ? pb : pa, maxPlies: maxPlies, recordSan: false); }
            finally { Shared.Dispose(pa); Shared.Dispose(pb); }
            results[i] = (a, b, MatchStats.ScoreFor(game.Result, aWhite));
            int n = Interlocked.Increment(ref done);
            if (schedule.Count >= 20 && n % Math.Max(1, schedule.Count / 10) == 0) Console.WriteLine($"  {n}/{schedule.Count} games...");
        });

        var rated = Ratings.Compute(players.Count, results, fixedRatings);
        Console.WriteLine();
        Console.WriteLine($"  {"#",-3} {"Player",-32} {"Rating",7} {"±",5} {"Games",6} {"Score",6}");
        int rank = 1;
        foreach (var r in rated.OrderByDescending(r => r.Rating))
        {
            string margin = fixedRatings.ContainsKey(r.Index) ? "fixed" : double.IsFinite(r.Margin) ? r.Margin.ToString("0") : "?";
            Console.WriteLine($"  {rank++,-3} {players[r.Index].Name,-32} {r.Rating,7:0} {margin,5} {r.Games,6} {r.Score * 100,5:0}%");
        }
        bool engineScale = fixedRatings.Keys.Any(i => players[i].Entry.Id == PlayerRegistry.StockfishId);
        Console.WriteLine(engineScale
            ? $"  Anchored to Stockfish's calibrated levels: engine-scale ratings (not chess.com or lichess ratings). ({sw.Elapsed.TotalSeconds:0.0} s)"
            : $"  Random is fixed at {Ratings.RandomAnchor:0} so ratings stay comparable between runs. ({sw.Elapsed.TotalSeconds:0.0} s)");

        var file = new RatingsFile
        {
            Anchor = string.Join(",", fixedRatings.Keys.Select(i => players[i].Spec)),
            AnchorRating = fixedRatings.Values.First(),
            EngineScale = engineScale,
            GamesPerPairing = gamesPerPair,
            Players = rated.Where(r => players.FindIndex(p => p.Spec == players[r.Index].Spec) == r.Index) // first copy only
                .OrderByDescending(r => r.Rating)
                .Select(r => new RatingsFile.Row(players[r.Index].Spec, players[r.Index].Name, r.Rating, r.Margin, r.Games, r.Score))
                .ToList(),
        };
        outPath ??= Directory.Exists(Path.Combine("src", "RlChess.Web", "wwwroot"))
            ? Path.Combine("src", "RlChess.Web", "wwwroot", "ratings.json")
            : "ratings.json";
        File.WriteAllText(outPath, file.ToJson());

        // History, for the website's "ratings over time" chart, and changes since the last run.
        var historyPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outPath))!, "ratings-history.json");
        var history = RatingsHistory.Parse(File.Exists(historyPath) ? File.ReadAllText(historyPath) : null);
        if (history.LastOnScale(engineScale) is { } last)
        {
            var changes = file.Players
                .Select(p => (p.Name, Now: p.Rating, Before: last.Players.FirstOrDefault(q => q.Spec == p.Spec)?.Rating))
                .Where(x => x.Before is not null && Math.Abs(x.Now - x.Before.Value) >= 1)
                .Select(x => $"{x.Name} {x.Now - x.Before!.Value:+0;-0}");
            if (changes.Any()) Console.WriteLine($"  Since last time ({last.When:d MMM}): {string.Join(", ", changes)}");
        }
        history.Add(file, DateTime.Now);
        File.WriteAllText(historyPath, history.ToJson());
        Console.WriteLine($"  Saved to {Path.GetFullPath(outPath)}" +
            (outPath.Contains("wwwroot") ? " (the website shows these after you push)" : ""));
        return 0;
    }
}
