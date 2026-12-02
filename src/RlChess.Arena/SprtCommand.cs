using System.Diagnostics;
using System.Text;
using RlChess.Engine;
using RlChess.Engine.Players;
using RlChess.Players;
using ChessGame = RlChess.Engine.Game;

/// <summary>
/// "sprt": did a change make a bot stronger? Plays the new version against the old one in pairs of
/// games from balanced openings (each side gets White once per opening) and stops as soon as the
/// answer is clear. See <see cref="Sprt"/> for the maths.
///
///   sprt --new minimax                 (old = the newest saved version, e.g. minimax-v1)
///   sprt --new minimax:3 --old minimax-v1:3 --elo1 20
/// </summary>
static class SprtCommand
{
    public static int Run(string[] args)
    {
        string? newSpec = null, oldSpec = null, summaryPath = null, recordPath = null, pgnPath = null, openingsPath = null;
        double elo0 = 0, elo1 = 10, alpha = 0.05, beta = 0.05;
        int maxGames = 4000, threads = Environment.ProcessorCount, maxPlies = 400, seed = 1;
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--new": newSpec = Next(); break;
                case "--old": oldSpec = Next(); break;
                case "--elo0": elo0 = double.Parse(Next()); break;
                case "--elo1": elo1 = double.Parse(Next()); break;
                case "--alpha": alpha = double.Parse(Next()); break;
                case "--beta": beta = double.Parse(Next()); break;
                case "--max-games": maxGames = Math.Max(2, int.Parse(Next())); break;
                case "--max-plies": maxPlies = int.Parse(Next()); break;
                case "--threads": var t = Next(); threads = t == "all" ? Environment.ProcessorCount : Math.Max(1, int.Parse(t)); break;
                case "--openings": openingsPath = Next(); break;
                case "--seed": seed = int.Parse(Next()); break;
                case "--summary": summaryPath = Next(); break;
                case "--record": recordPath = Next(); break;
                case "--pgn": pgnPath = Next(); break;
                default: Console.Error.WriteLine($"Unknown sprt option '{args[i]}'."); return 1;
            }
        }
        if (newSpec is null)
        {
            Console.Error.WriteLine("Usage: sprt --new <bot> [--old <bot>] [--elo0 0] [--elo1 10] [--max-games 4000]");
            return 1;
        }
        if (!PlayerRegistry.TryParse(newSpec, out var newEntry, out var newLevel, out var err)) { Console.Error.WriteLine(err); return 1; }
        if (oldSpec is null)
        {
            var previous = LatestSavedVersion(newEntry);
            if (previous is null)
            {
                Console.Error.WriteLine($"{newEntry.DisplayName} has no saved version to compare with. Save one first (python3 tools/freeze-bot.py), or give --old.");
                return 1;
            }
            // Same level as the new one, if both have levels.
            oldSpec = previous.Spec(previous.Levels is not null ? newLevel : null);
        }
        if (!PlayerRegistry.TryParse(oldSpec, out var oldEntry, out var oldLevel, out err)) { Console.Error.WriteLine(err); return 1; }
        string newName = newEntry.Label(newLevel), oldName = oldEntry.Label(oldLevel);

        var openings = LoadOpenings(openingsPath);
        var rng = new Random(seed);
        var order = openings.OrderBy(_ => rng.Next()).ToList();

        var sprt = new Sprt(elo0, elo1, alpha, beta);
        Console.WriteLine($"SPRT: {newName} (new) vs {oldName} (old). Testing whether new is at least {elo1:0} Elo better (vs {elo0:0}),");
        Console.WriteLine($"  {alpha:P0} false-positive / {beta:P0} false-negative risk, up to {maxGames} games, {order.Count} openings, {threads} thread(s).");

        var gate = new object();
        var pgn = pgnPath is null ? null : new StringBuilder();
        int nextPair = 0, maxPairs = maxGames / 2;
        bool done = false;
        var sw = Stopwatch.StartNew();
        var lastPrint = TimeSpan.Zero;

        void Worker()
        {
            while (true)
            {
                int pair;
                lock (gate)
                {
                    if (done || nextPair >= maxPairs) return;
                    pair = nextPair++;
                }
                var (fen, openingName) = order[pair % order.Count];
                double[] scores = new double[2];
                ChessGame[] games = new ChessGame[2];
                for (int g = 0; g < 2; g++)
                {
                    bool newWhite = g == 0;
                    IPlayer pn = newEntry.CreatePlayer(newLevel), po = oldEntry.CreatePlayer(oldLevel);
                    try { games[g] = MatchRunner.PlayGame(newWhite ? pn : po, newWhite ? po : pn, fen, maxPlies, recordSan: pgn is not null); }
                    finally { Shared.Dispose(pn); Shared.Dispose(po); }
                    scores[g] = MatchStats.ScoreFor(games[g].Result, newWhite);
                }
                lock (gate)
                {
                    if (done) return;
                    sprt.AddPair(scores[0], scores[1]);
                    if (pgn is not null)
                        for (int g = 0; g < 2; g++)
                            pgn.Append(games[g].ToPgn(g == 0 ? newName : oldName, g == 0 ? oldName : newName,
                                eventName: $"SPRT {newName} vs {oldName}: {openingName}")).Append('\n');
                    if (sprt.Result != Sprt.Outcome.Running) done = true;
                    if (sw.Elapsed - lastPrint > TimeSpan.FromSeconds(5) || done)
                    {
                        lastPrint = sw.Elapsed;
                        Console.WriteLine($"  {sprt.Games,5} games  W{sprt.Wins} D{sprt.Draws} L{sprt.Losses}  {sprt.Progress}");
                    }
                }
            }
        }

        var workers = Enumerable.Range(0, threads).Select(_ => new Thread(Worker) { IsBackground = true }).ToList();
        workers.ForEach(w => w.Start());
        workers.ForEach(w => w.Join());
        sw.Stop();

        var elo = sprt.Elo is { } e ? $"{e.Diff:+0;-0;0} ± {e.Margin:0}" : (sprt.Score >= 0.5 ? "far above (won everything)" : "far below (lost everything)");
        Console.WriteLine();
        Console.WriteLine($"  {sprt.Verdict(newName, oldName)}");
        Console.WriteLine($"  {sprt.Games} games: {sprt.Wins} wins, {sprt.Draws} draws, {sprt.Losses} losses for {newName} ({sprt.Score * 100:0.0}%), Elo {elo}.");
        Console.WriteLine($"  Pairs [lost both, ..., won both]: [{string.Join(", ", sprt.Pentanomial)}]. {sw.Elapsed.TotalSeconds:0} s.");
        if (sprt.Result == Sprt.Outcome.Running)
            Console.WriteLine($"  Hit the {maxGames}-game limit before deciding: no clear difference yet (more games, or a bigger --elo1, would settle it).");

        if (pgnPath is not null) { File.WriteAllText(pgnPath, pgn!.ToString()); Console.WriteLine($"  Games saved to {pgnPath}"); }
        if (summaryPath is not null)
        {
            var icon = sprt.Result switch { Sprt.Outcome.Better => "✅", Sprt.Outcome.NotBetter => sprt.Score < 0.5 ? "❌" : "➖", _ => "❔" };
            var md = new StringBuilder();
            md.AppendLine($"### {icon} {newName} vs {oldName}");
            md.AppendLine();
            md.AppendLine($"**{sprt.Verdict(newName, oldName)}**");
            md.AppendLine();
            md.AppendLine("| Games | Wins | Draws | Losses | Score | Elo | LLR |");
            md.AppendLine("|---|---|---|---|---|---|---|");
            md.AppendLine($"| {sprt.Games} | {sprt.Wins} | {sprt.Draws} | {sprt.Losses} | {sprt.Score * 100:0.0}% | {elo} | {sprt.Llr:0.00} ({sprt.LowerBound:0.00}, {sprt.UpperBound:0.00}) |");
            md.AppendLine();
            md.AppendLine($"Test: is the new version at least {elo1:0} Elo better (rather than {elo0:0})? Openings from a balanced set of {order.Count}; each played with both colours.");
            File.AppendAllText(summaryPath, md.ToString());
        }
        if (recordPath is not null)
        {
            // One result per line (JSON), for the website's Bots page ("Version tests").
            var record = System.Text.Json.JsonSerializer.Serialize(new
            {
                date = DateTime.UtcNow.ToString("yyyy-MM-dd"),
                @new = newName, old = oldName,
                result = sprt.Result switch { Sprt.Outcome.Better => "better", Sprt.Outcome.NotBetter => sprt.Elo is { } r && r.Diff + r.Margin < 0 ? "worse" : "same", _ => "undecided" },
                verdict = sprt.Verdict(newName, oldName),
                games = sprt.Games, wins = sprt.Wins, draws = sprt.Draws, losses = sprt.Losses,
                elo = sprt.Elo is { } x ? Math.Round(x.Diff) : (double?)null,
                margin = sprt.Elo is { } y ? Math.Round(y.Margin) : (double?)null,
            });
            File.AppendAllText(recordPath, record + "\n");
        }
        // Exit code: 0 = better, 2 = not better, 3 = undecided (so scripts can react).
        return sprt.Result switch { Sprt.Outcome.Better => 0, Sprt.Outcome.NotBetter => 2, _ => 3 };
    }

    /// <summary>The newest frozen copy of a bot (e.g. minimax → minimax-v2), or null.</summary>
    public static PlayerRegistry.Entry? LatestSavedVersion(PlayerRegistry.Entry entry) =>
        PlayerRegistry.All
            .Where(e => e.Version is not null && e.Id != entry.Id && e.Id.StartsWith(entry.Id + "-", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => VersionNumber(e.Version!))
            .LastOrDefault();

    private static double VersionNumber(string v) =>
        double.TryParse(new string(v.SkipWhile(c => !char.IsDigit(c)).ToArray()).Replace('_', '.'),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;

    /// <summary>Balanced opening positions (FEN, name). Falls back to the normal start if the file is missing.</summary>
    public static List<(string Fen, string Name)> LoadOpenings(string? path)
    {
        path ??= Path.Combine(AppContext.BaseDirectory, "Data", "openings-suite.epd");
        if (!File.Exists(path)) return [(Position.StartFen, "Starting position")];
        return File.ReadLines(path)
            .Select(l => l.Split('\t'))
            .Where(p => p.Length >= 1 && p[0].Length > 10)
            .Select(p => (p[0], p.Length > 1 ? p[1] : ""))
            .ToList();
    }
}
