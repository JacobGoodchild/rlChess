using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RlChess.Engine;
using RlChess.Players;

/// <summary>
/// "puzzles": how good are your bots at tactics? Each bot tries a spread of lichess puzzles (easy to
/// very hard) and gets a puzzle rating, like a person's on lichess: the rating at which it would solve
/// half the puzzles. Without --bot, every one of your bots is tested and the results are saved for the
/// website's Bots page (wwwroot/puzzle-ratings.json).
/// </summary>
static class PuzzlesCommand
{
    public static int Run(string[] args)
    {
        string? botsArg = null, outPath = null;
        int count = 600, threads = Environment.ProcessorCount, seed = 1;
        bool verbose = false;
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--bot" or "--bots": botsArg = Next(); break;
                case "--count": count = Math.Max(10, int.Parse(Next())); break;
                case "--out": outPath = Next(); break;
                case "--seed": seed = int.Parse(Next()); break;
                case "--verbose": verbose = true; break;
                case "--threads": var t = Next(); threads = t == "all" ? Environment.ProcessorCount : Math.Max(1, int.Parse(t)); break;
                default: Console.Error.WriteLine($"Unknown puzzles option '{args[i]}'."); return 1;
            }
        }
        var file = Path.Combine(AppContext.BaseDirectory, "Data", "puzzles.tsv");
        if (!File.Exists(file)) { Console.Error.WriteLine($"Puzzle file missing: {file}"); return 1; }
        var all = Puzzle.ParseAll(File.ReadAllText(file));
        // An even spread over ratings: every n-th puzzle of the (rating-sorted) file.
        var rng = new Random(seed);
        var chosen = all.OrderBy(p => p.Rating).Where((_, i) => i % Math.Max(1, all.Count / count) == 0).Take(count).ToList();

        var specs = botsArg?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                    ?? PlayerRegistry.OwnBots.Where(e => e.Id != "random").Select(e => e.Spec(null)).ToList();
        var saved = new List<(string Spec, string Name, double Rating, double Margin, int Tried, int Solved)>();
        foreach (var spec in specs)
        {
            if (!PlayerRegistry.TryParse(spec, out var entry, out var level, out var err)) { Console.Error.WriteLine(err); return 1; }
            var results = new (int Rating, bool Solved)[chosen.Count];
            var sw = Stopwatch.StartNew();
            Parallel.For(0, chosen.Count, new ParallelOptions { MaxDegreeOfParallelism = threads },
                () => entry.CreatePlayer(level),
                (i, _, player) =>
                {
                    bool ok;
                    try { ok = PuzzleAttempt.Try(chosen[i], player); }
                    catch (Exception e) when (e is not OutOfMemoryException) { ok = false; }
                    results[i] = (chosen[i].Rating, ok);
                    return player;
                },
                Shared.Dispose);
            var (rating, margin) = PuzzleRating.Estimate(results);
            int solved = results.Count(r => r.Solved);
            string name = entry.Label(level);
            Console.WriteLine($"{name}: puzzle rating {rating:0} ± {margin:0} (solved {solved} of {chosen.Count}, {sw.Elapsed.TotalSeconds:0.0} s)");
            // Solve rate by difficulty, so you can see where it stops coping.
            var bands = results.GroupBy(r => r.Rating < 1000 ? "under 1000" : r.Rating < 1500 ? "1000-1499" : r.Rating < 2000 ? "1500-1999" : r.Rating < 2500 ? "2000-2499" : "2500+")
                .Select(g => $"{g.Key}: {100.0 * g.Count(x => x.Solved) / g.Count():0}%");
            Console.WriteLine($"  solved by puzzle rating: {string.Join(" · ", bands)}");
            if (verbose)
            {
                var themes = chosen.Select((p, i) => (p, results[i].Solved)).SelectMany(x => x.p.Themes.Select(t => (t, x.Solved)))
                    .GroupBy(x => x.t).Where(g => g.Count() >= 15)
                    .Select(g => (Theme: g.Key, Rate: g.Count(x => x.Solved) / (double)g.Count())).OrderBy(x => x.Rate).ToList();
                Console.WriteLine($"  hardest themes: {string.Join(", ", themes.Take(4).Select(t => $"{Puzzle.ThemeName(t.Theme)} {t.Rate * 100:0}%"))}");
                Console.WriteLine($"  easiest themes: {string.Join(", ", themes.TakeLast(4).Reverse().Select(t => $"{Puzzle.ThemeName(t.Theme)} {t.Rate * 100:0}%"))}");
            }
            saved.Add((entry.Spec(level), name, rating, margin, chosen.Count, solved));
        }

        if (botsArg is null || outPath is not null)
        {
            outPath ??= Directory.Exists(Path.Combine("src", "RlChess.Web", "wwwroot"))
                ? Path.Combine("src", "RlChess.Web", "wwwroot", "puzzle-ratings.json") : "puzzle-ratings.json";
            var json = JsonSerializer.Serialize(new
            {
                updated = DateTime.UtcNow.ToString("yyyy-MM-dd"),
                puzzles = chosen.Count,
                players = saved.Select(s => new { spec = s.Spec, name = s.Name, rating = Math.Round(s.Rating), margin = Math.Round(s.Margin), tried = s.Tried, solved = s.Solved }),
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(outPath, json + "\n");
            Console.WriteLine($"Saved to {Path.GetFullPath(outPath)}");
        }
        return 0;
    }
}
