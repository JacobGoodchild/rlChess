using RlChess.Engine;
using RlChess.Engine.Coach;
using RlChess.Engine.Lessons;

namespace RlChess.Web.Services;

/// <summary>The lessons (wwwroot/lessons: index.json plus one file per lesson), loaded when first needed.</summary>
public sealed class LessonLibrary(HttpClient http, PuzzleBank puzzles)
{
    private Task<List<Lesson>>? _index;
    private readonly Dictionary<string, Task<Lesson?>> _lessons = new();

    public Task<List<Lesson>> IndexAsync() => _index ??= LoadIndex();

    private async Task<List<Lesson>> LoadIndex()
    {
        try { return Lesson.ParseIndex(await http.GetStringAsync("lessons/index.json")); }
        catch (Exception e) { Console.WriteLine($"[rlChess] Couldn't load the lessons: {e.Message}"); _index = null; return []; }
    }

    public Task<Lesson?> GetAsync(string id)
    {
        if (!_lessons.TryGetValue(id, out var t)) _lessons[id] = t = Load(id);
        return t;
    }

    private async Task<Lesson?> Load(string id)
    {
        try { return Lesson.Parse(await http.GetStringAsync($"lessons/{Uri.EscapeDataString(id)}.json")); }
        catch (Exception e) { Console.WriteLine($"[rlChess] Couldn't load lesson {id}: {e.Message}"); _lessons.Remove(id); return null; }
    }

    /// <summary>
    /// The check-up: two "you try" positions from each band (taken from the lessons, so already checked by
    /// Stockfish), easiest first. Returns the quiz as a lesson, and the band of each step.
    /// </summary>
    public async Task<(Lesson Quiz, List<int> Bands)> CheckupAsync()
    {
        var steps = new List<LessonStep>();
        var bands = new List<int>();
        foreach (var group in (await IndexAsync()).Where(l => l.Band < 4).GroupBy(l => l.Band).OrderBy(g => g.Key))
        {
            int taken = 0;
            foreach (var meta in group)
            {
                if (taken == 2) break;
                if (await GetAsync(meta.Id) is not { } lesson) continue;
                var starts = lesson.StartPositions();
                int i = lesson.Steps.ToList().FindIndex(s => s.Kind == StepKind.Try && s.Moves.Count <= 3);
                if (i < 0) continue;
                var t = lesson.Steps[i];
                steps.Add(new LessonStep
                {
                    Kind = StepKind.Try, Fen = starts[i].ToFen(), Text = t.Text, Moves = t.Moves, Accept = t.Accept,
                    Mate = t.Mate, Why = t.Why, Hint = null,
                });
                bands.Add(group.Key);
                taken++;
            }
        }
        var quiz = new Lesson
        {
            Id = "checkup", Title = "Where should I start?", Hook = "A quick check-up", Band = 0, Icon = "K", Steps = steps,
        };
        return (quiz, bands);
    }

    /// <summary>How often each mistake id comes up in a Coach report (causes and tactic motifs).</summary>
    public static Dictionary<string, int> MistakeCounts(CoachReport r)
    {
        var d = new Dictionary<string, int>();
        foreach (var l in r.Leaks) d[l.Id] = d.GetValueOrDefault(l.Id) + l.Findings.Count;
        foreach (var m in r.Motifs) d[m.Id] = d.GetValueOrDefault(m.Id) + m.Findings.Count;
        return d;
    }

    /// <summary>The lesson that teaches a mistake id best (the first in the index that lists it), or null.</summary>
    public async Task<Lesson?> ForMistake(string mistakeId) => (await IndexAsync()).FirstOrDefault(l => l.Leaks.Contains(mistakeId));

    /// <summary>
    /// Exercise puzzles for a lesson: its themes, near the player's rating (or the lesson's band),
    /// widening the range until there are enough, shuffled.
    /// </summary>
    public async Task<List<Puzzle>> Exercises(Lesson lesson, int? rating, int count, Random rng)
    {
        var all = new List<Puzzle>();
        foreach (var t in lesson.Themes) all.AddRange(await puzzles.ThemeAsync(t));
        all = all.DistinctBy(p => p.Id).ToList();
        var (lo, hi) = Lesson.BandRatings[lesson.Band];
        int target = rating is int r ? Math.Clamp(r, lo - 200, hi + 300) : (lo + hi) / 2;
        for (int width = 200; width <= 1600; width += 200)
        {
            var near = all.Where(p => Math.Abs(p.Rating - target) <= width).ToList();
            if (near.Count >= count * 2 || width == 1600) return near.OrderBy(_ => rng.Next()).Take(count).ToList();
        }
        return [];
    }
}
