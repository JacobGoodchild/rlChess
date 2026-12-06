using RlChess.Engine.Lessons;
using Xunit;

namespace RlChess.Engine.Tests;

/// <summary>
/// Every lesson file passes the checks that need no engine (legal positions and moves, real mates,
/// index matches). The Stockfish checks run with: dotnet run --project src/RlChess.Arena -- lessons
/// </summary>
public class LessonContentTests
{
    private static string Folder()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "RlChess.Web", "wwwroot", "lessons"))) dir = Path.GetDirectoryName(dir);
        return Path.Combine(dir ?? throw new DirectoryNotFoundException("lessons folder"), "src", "RlChess.Web", "wwwroot", "lessons");
    }

    [Fact]
    public void EveryLessonIsValid()
    {
        var folder = Folder();
        var index = Lesson.ParseIndex(File.ReadAllText(Path.Combine(folder, "index.json")));
        Assert.True(index.Count >= 10);
        Assert.Equal(index.Count, index.Select(l => l.Id).Distinct().Count());
        var problems = new List<string>();
        foreach (var meta in index)
        {
            var lesson = Lesson.Parse(File.ReadAllText(Path.Combine(folder, meta.Id + ".json")));
            if (lesson.Title != meta.Title || lesson.Band != meta.Band || lesson.Hook != meta.Hook) problems.Add($"{meta.Id}: differs from index.json");
            problems.AddRange(LessonCheck.Problems(lesson));
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void TheCheckerCatchesBadContent()
    {
        var bad = Lesson.Parse("""
            { "id": "bad", "title": "Bad", "band": 2, "steps": [
              { "kind": "try", "fen": "6k1/5ppp/8/8/8/8/8/R5K1 w - - 0 1", "text": "x", "moves": ["Ra7"], "mate": true },
              { "kind": "show", "fen": "8/8/8/8/8/8/8/8 w - - 0 1", "text": "x", "moves": ["e4"] },
              { "kind": "show", "fen": "4k3/8/8/8/8/8/8/4K3 w - - 0 1", "text": "x", "moves": ["Ke2", "Kd9"] }
            ] }
            """);
        var p = LessonCheck.Problems(bad);
        Assert.Contains(p, x => x.Contains("claims mate"));
        Assert.Contains(p, x => x.Contains("bad FEN") || x.Contains("king"));
        Assert.Contains(p, x => x.Contains("isn't legal"));
        Assert.Contains(p, x => x.Contains("no recap"));
    }
}

public class LessonProgressTests
{
    private static Lesson L(string id, int band, params string[] leaks) => new() { Id = id, Title = id, Band = band, Leaks = leaks };

    [Fact]
    public void ProgressRoundTripsAndMastery()
    {
        var p = new LessonProgress { Done = true }.WithRound(5, 8);
        Assert.False(p.Mastered); // 5/8 < 80%
        p = p.WithRound(7, 8);
        Assert.True(p.Mastered);
        Assert.False(new LessonProgress().WithRound(8, 8).Mastered); // the lesson itself isn't done
        Assert.False((new LessonProgress { Done = true }).WithRound(4, 4).Mastered); // round too small
        var back = LessonProgress.Parse(LessonProgress.Write(new Dictionary<string, LessonProgress> { ["forks"] = p }));
        Assert.Equal(p.Right, back["forks"].Right);
        Assert.Equal(p.BestRound, back["forks"].BestRound, 3);
        Assert.True(back["forks"].Mastered);
        Assert.Empty(LessonProgress.Parse("garbage"));
    }

    [Fact]
    public void RecommendationsCoverDifferentMistakes()
    {
        var lessons = new[]
        {
            L("blunder-check", 2, "hung-piece", "lost-material"), L("forcing", 3, "lost-material"), L("defender", 2, "tactic-against", "lost-material"),
            L("forks", 1, "fork-against"), L("pins", 1, "pin-against"), L("beginner", 0),
        };
        var counts = new Dictionary<string, int> { ["hung-piece"] = 25, ["lost-material"] = 20, ["fork-against"] = 26, ["pin-against"] = 16 };
        var picks = LessonProgress.Recommend(lessons, counts, 1550, _ => new LessonProgress());
        Assert.Equal(3, picks.Count);
        Assert.Contains(picks, l => l.Id == "forks");
        Assert.Contains(picks, l => l.Id == "blunder-check");
        Assert.DoesNotContain(picks, l => l.Id == "beginner");
        // Mastered lessons aren't suggested again.
        var again = LessonProgress.Recommend(lessons, counts, 1550, id => id == "forks" ? new LessonProgress { Done = true, BestRound = 1, BestRoundSize = 8 } : new LessonProgress());
        Assert.DoesNotContain(again, l => l.Id == "forks");
    }
}
