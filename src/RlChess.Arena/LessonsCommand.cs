using System.Diagnostics;
using RlChess.Engine;
using RlChess.Engine.Lessons;

/// <summary>
/// "lessons [folder] [--depth N]": checks every lesson in src/RlChess.Web/wwwroot/lessons.
/// First the checks that need no engine (legal positions and moves, mates are mates, the index matches),
/// then with Stockfish, for every "you try" move: the answer is the best move (or as good as it), no
/// move that isn't accepted is about as good (else it must be listed in "accept"), and the opponent's
/// replies in the line are sensible defences. Exit code 1 if anything is wrong.
/// </summary>
static class LessonsCommand
{
    /// <summary>A move is "as good" as the best if it keeps within this many win% (or mates at least as fast).</summary>
    const double SameWithin = 8;

    public static int Run(string[] args)
    {
        string folder = Path.Combine("src", "RlChess.Web", "wwwroot", "lessons");
        int depth = 16;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--fen")
            {
                // Design helper: every legal move of one position, scored.
                var pos = Position.FromFen(args[++i]);
                using var e = new MultiLine(StockfishProcess.Find() ?? throw new StockfishMissingException());
                foreach (var (m, sc) in e.All(pos, depth)) Console.Write($"{Notation.ToSan(pos, m)} {sc} ({sc.WinPercent:0}%)  ");
                Console.WriteLine();
                continue;
            }
            if (args[i] == "--depth") depth = int.Parse(args[++i]);
            else folder = args[i];
        }
        if (args.Contains("--fen")) return 0;
        var problems = new List<string>();
        var warnings = new List<string>();
        var index = Lesson.ParseIndex(File.ReadAllText(Path.Combine(folder, "index.json")));
        var lessons = new List<Lesson>();
        foreach (var meta in index)
        {
            string file = Path.Combine(folder, meta.Id + ".json");
            if (!File.Exists(file)) { problems.Add($"{meta.Id}: listed in index.json but {file} is missing"); continue; }
            var l = Lesson.Parse(File.ReadAllText(file));
            if (l.Id != meta.Id || l.Title != meta.Title || l.Band != meta.Band) problems.Add($"{meta.Id}: id/title/band differ from index.json");
            problems.AddRange(LessonCheck.Problems(l));
            lessons.Add(l);
        }
        foreach (var f in Directory.GetFiles(folder, "*.json"))
        {
            string id = Path.GetFileNameWithoutExtension(f);
            if (id != "index" && index.All(m => m.Id != id)) problems.Add($"{id}.json isn't listed in index.json");
        }

        string? path = StockfishProcess.Find();
        if (path is null) { Console.Error.WriteLine("Stockfish not found: only the checks without an engine were run."); }
        else
        {
            using var sf = new MultiLine(path);
            var timer = Stopwatch.StartNew();
            int checkedMoves = 0;
            foreach (var l in lessons.Where(l => LessonCheck.Problems(l).Count == 0))
            {
                var starts = l.StartPositions();
                for (int i = 0; i < l.Steps.Count; i++)
                {
                    var s = l.Steps[i];
                    if (s.Kind != StepKind.Try || LessonCheck.Problems(l).Any(p => p.StartsWith($"{l.Id} step {i + 1}:"))) continue;
                    var p = starts[i].Clone();
                    for (int k = 0; k < s.Moves.Count; k++)
                    {
                        Notation.TryParseSan(p, s.Moves[k], out var played);
                        var lines = sf.All(p, depth);
                        string where = $"{l.Id} step {i + 1} move {k + 1} ({s.Moves[k]})";
                        var top = lines[0];
                        var mine = lines.FirstOrDefault(x => x.Move == played);
                        if (k % 2 == 0)
                        {
                            checkedMoves++;
                            var accepted = new HashSet<Move> { played };
                            if (k == 0) foreach (var a in s.Accept) if (Notation.TryParseSan(p, a, out var am)) accepted.Add(am);
                            if (mine.Move.IsNone) { problems.Add($"{where}: Stockfish didn't score it"); break; }
                            if (!AsGood(mine.Score, top.Score)) problems.Add($"{where}: not the best move: {San(p, top.Move)} ({top.Score}) beats it ({mine.Score})");
                            foreach (var x in lines.Where(x => !accepted.Contains(x.Move) && AsGood(x.Score, mine.Score)))
                            {
                                // Later moves in a line: the website judges other moves with Stockfish anyway, so only a warning.
                                var msg = $"{where}: {San(p, x.Move)} ({x.Score}) is about as good as the answer ({mine.Score})";
                                if (k == 0) problems.Add(msg + " — add it to \"accept\" or pick a clearer position"); else warnings.Add(msg);
                            }
                            foreach (var a in accepted.Where(a => a != played))
                            {
                                var ax = lines.FirstOrDefault(x => x.Move == a);
                                if (ax.Move.IsNone || !AsGood(ax.Score, mine.Score)) problems.Add($"{where}: accepted move {San(p, a)} ({ax.Score}) isn't as good as the answer");
                            }
                        }
                        else if (!mine.Move.IsNone && WinGap(top.Score, mine.Score) > 15)
                            warnings.Add($"{where}: the reply isn't their best defence ({San(p, top.Move)} {top.Score} vs {mine.Score})");
                        p.MakeMove(played);
                    }
                }
            }
            Console.WriteLine($"Stockfish checked {checkedMoves} answers at depth {depth} in {timer.Elapsed.TotalSeconds:F0} s.");
        }

        int steps = lessons.Sum(l => l.Steps.Count), tries = lessons.Sum(l => l.Steps.Count(s => s.Kind == StepKind.Try));
        Console.WriteLine($"{lessons.Count} lessons, {steps} steps, {tries} 'you try' positions.");
        for (int b = 0; b < 5; b++) Console.WriteLine($"  {Lesson.BandNames[b]} ({Lesson.BandRanges[b]}): {lessons.Count(l => l.Band == b)}");
        foreach (var w in warnings) Console.WriteLine("note: " + w);
        foreach (var p in problems) Console.WriteLine("PROBLEM: " + p);
        Console.WriteLine(problems.Count == 0 ? "All lessons pass." : $"{problems.Count} problem(s).");
        return problems.Count == 0 ? 0 : 1;
    }

    static string San(Position p, Move m) => Notation.ToSan(p, m);

    static double WinGap(EvalScore best, EvalScore other) => best.WinPercent - other.WinPercent;

    static bool AsGood(EvalScore x, EvalScore than)
    {
        if (than.Mate is int tm && tm > 0) return x.Mate is int xm && xm > 0 && xm <= tm;
        return WinGap(than, x) < SameWithin;
    }

    /// <summary>Stockfish scoring every legal move (MultiPV = number of moves).</summary>
    sealed class MultiLine : IDisposable
    {
        private readonly Process _p;

        public MultiLine(string path)
        {
            _p = Process.Start(new ProcessStartInfo(path) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false })!;
            Send("uci"); Wait("uciok");
            Send("setoption name Threads value 2");
            Send("setoption name Hash value 64");
        }

        public List<(Move Move, EvalScore Score)> All(Position p, int depth)
        {
            int n = p.GetLegalMoves().Count;
            Send($"setoption name MultiPV value {Math.Min(n, 60)}");
            Send("ucinewgame");
            Send("isready"); Wait("readyok");
            Send($"position fen {p.ToFen()}");
            Send($"go depth {depth}");
            var latest = new Dictionary<int, (Move, EvalScore)>();
            string? line;
            while ((line = _p.StandardOutput.ReadLine()) is not null)
            {
                if (line.StartsWith("bestmove")) break;
                if (!line.StartsWith("info ") || !line.Contains(" pv ") || line.Contains("bound")) continue;
                var t = line.Split(' ');
                int mpv = 1; EvalScore? score = null; Move? first = null;
                for (int i = 1; i < t.Length; i++)
                {
                    if (t[i] == "multipv") mpv = int.Parse(t[++i]);
                    else if (t[i] == "score") { int v = int.Parse(t[i + 2]); score = t[i + 1] == "mate" ? EvalScore.MateIn(v) : EvalScore.FromCentipawns(v); i += 2; }
                    else if (t[i] == "pv") { if (Notation.TryParseUci(p, t[i + 1], out var m)) first = m; break; }
                }
                if (score is { } sc && first is Move fm) latest[mpv] = (fm, sc);
            }
            return latest.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
        }

        private void Send(string c) { _p.StandardInput.WriteLine(c); _p.StandardInput.Flush(); }
        private void Wait(string token) { string? l; while ((l = _p.StandardOutput.ReadLine()) is not null) if (l.StartsWith(token)) return; }

        public void Dispose()
        {
            try { Send("quit"); if (!_p.WaitForExit(1000)) _p.Kill(); } catch (Exception) { }
            _p.Dispose();
        }
    }
}
