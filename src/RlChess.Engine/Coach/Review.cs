namespace RlChess.Engine.Coach;

/// <summary>Spaced repetition for mistake puzzles: right → wait longer (1, 3, 7, 21, 60 days); wrong → back to tomorrow.</summary>
public sealed record ReviewCard(string Id, DateOnly Due, int Step, int Reps, int Lapses)
{
    public static readonly int[] IntervalDays = [1, 3, 7, 21, 60];

    /// <summary>A new card is due straight away.</summary>
    public static ReviewCard New(string id, DateOnly today) => new(id, today, 0, 0, 0);

    public bool IsDue(DateOnly today) => Due <= today;

    /// <summary>The card after an attempt on <paramref name="today"/>.</summary>
    public ReviewCard After(bool correct, DateOnly today)
    {
        if (!correct) return this with { Due = today.AddDays(IntervalDays[0]), Step = 0, Reps = Reps + 1, Lapses = Lapses + 1 };
        int step = Math.Min(Step, IntervalDays.Length - 1);
        return this with { Due = today.AddDays(IntervalDays[step]), Step = Step + 1, Reps = Reps + 1 };
    }

    /// <summary>One line: id,due(yyyy-MM-dd),step,reps,lapses.</summary>
    public string Encode() => $"{Id},{Due:yyyy-MM-dd},{Step},{Reps},{Lapses}";

    public static ReviewCard? Decode(string line)
    {
        var f = line.Split(',');
        if (f.Length != 5 || !DateOnly.TryParseExact(f[1], "yyyy-MM-dd", out var due)) return null;
        return int.TryParse(f[2], out var step) && int.TryParse(f[3], out var reps) && int.TryParse(f[4], out var lapses)
            ? new ReviewCard(f[0], due, step, reps, lapses) : null;
    }
}
