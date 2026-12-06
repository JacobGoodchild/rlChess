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
