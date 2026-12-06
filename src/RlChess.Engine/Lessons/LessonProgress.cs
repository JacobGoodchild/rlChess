namespace RlChess.Engine.Lessons;

/// <summary>How far a player is with one lesson.</summary>
public sealed record LessonProgress
{
    /// <summary>Reached the end of the lesson's steps.</summary>
    public bool Done { get; init; }
    /// <summary>Exercises solved first time / tried, over all rounds.</summary>
    public int Right { get; init; }
    public int Tried { get; init; }
    /// <summary>Best exercise round, as a fraction (0–1), and its size.</summary>
    public double BestRound { get; init; }
    public int BestRoundSize { get; init; }
    public DateTime? Last { get; init; }

    /// <summary>A round of at least <see cref="MasteryRound"/> exercises with <see cref="MasteryShare"/> solved first time.</summary>
    public bool Mastered => Done && BestRoundSize >= MasteryRound && BestRound >= MasteryShare;

    public const int MasteryRound = 6;
    public const double MasteryShare = 0.8;

    public string State => Mastered ? "mastered" : Done ? "done" : Tried > 0 || Last is not null ? "started" : "new";

    /// <summary>Adds an exercise round.</summary>
    public LessonProgress WithRound(int right, int size) => this with
    {
        Right = Right + right,
        Tried = Tried + size,
        BestRound = size >= MasteryRound ? Math.Max(BestRound, (double)right / size) : BestRound,
        BestRoundSize = Math.Max(BestRoundSize, size),
        Last = DateTime.UtcNow,
    };

    /// <summary>One line per lesson: "id|done|right|tried|best|size|last".</summary>
    public static string Write(IReadOnlyDictionary<string, LessonProgress> all) => string.Join('\n', all.Select(kv =>
        $"{kv.Key}|{(kv.Value.Done ? 1 : 0)}|{kv.Value.Right}|{kv.Value.Tried}|{kv.Value.BestRound.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}|{kv.Value.BestRoundSize}|{kv.Value.Last?.ToString("o") ?? ""}"));

    public static Dictionary<string, LessonProgress> Parse(string? text)
    {
        var d = new Dictionary<string, LessonProgress>();
        foreach (var line in (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('|');
            if (f.Length < 6) continue;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            d[f[0]] = new LessonProgress
            {
                Done = f[1] == "1",
                Right = int.TryParse(f[2], out var r) ? r : 0,
                Tried = int.TryParse(f[3], out var t) ? t : 0,
                BestRound = double.TryParse(f[4], System.Globalization.NumberStyles.Float, ci, out var b) ? b : 0,
                BestRoundSize = int.TryParse(f[5], out var s) ? s : 0,
                Last = f.Length > 6 && DateTime.TryParse(f[6], ci, System.Globalization.DateTimeStyles.RoundtripKind, out var l) ? l : null,
            };
        }
        return d;
    }

    /// <summary>
    /// Lessons for a player: those whose mistake ids come up most in their games (the lesson's first id counts
    /// fully, the others half), nudged towards their rating band, skipping mastered ones. Picked one at a time,
    /// and a mistake that's already covered by a pick counts for less, so the suggestions cover different weaknesses.
    /// </summary>
    public static List<Lesson> Recommend(IEnumerable<Lesson> lessons, IReadOnlyDictionary<string, int> mistakeCounts, int? rating,
        Func<string, LessonProgress> progress, int max = 3)
    {
        int band = rating is int r ? Lesson.BandOf(r) : 2;
        var pool = lessons.Where(l => !progress(l.Id).Mastered && l.Leaks.Any(mistakeCounts.ContainsKey)).ToList();
        var covered = new HashSet<string>();
        var picks = new List<Lesson>();
        while (picks.Count < max && pool.Count > 0)
        {
            double Score(Lesson l)
            {
                double s = 0;
                for (int i = 0; i < l.Leaks.Count; i++)
                    s += mistakeCounts.GetValueOrDefault(l.Leaks[i]) * (i == 0 ? 1 : 0.5) * (covered.Contains(l.Leaks[i]) ? 0.25 : 1);
                return s * (progress(l.Id).Done ? 0.5 : 1) - 1.5 * Math.Abs(l.Band - band);
            }
            var best = pool.MaxBy(Score)!;
            if (Score(best) <= 0) break;
            picks.Add(best);
            pool.Remove(best);
            foreach (var id in best.Leaks) covered.Add(id);
        }
        return picks;
    }
}
