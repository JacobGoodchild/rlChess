namespace RlChess.Engine;

/// <summary>
/// The "sequential probability ratio test" (SPRT) that chess engine developers use to decide whether
/// a change made a bot stronger. Games are played in pairs (the same opening, each side gets White
/// once), and after every pair the test asks: is it now clear that the new version is at least
/// <see cref="Elo1"/> points better, or clear that it isn't better than <see cref="Elo0"/>? It stops as
/// soon as either is clear, so a big improvement is confirmed in a few dozen games and a tiny one
/// takes longer. The chance of a wrong answer is set by <see cref="Alpha"/> and <see cref="Beta"/>.
///
/// The maths is the normal-approximation "GSPRT" over game-pair scores (as used by fishtest and
/// OpenBench): pair scores are 0, ¼, ½, ¾ or 1 for the new version.
/// </summary>
public sealed class Sprt
{
    public double Elo0 { get; }
    public double Elo1 { get; }
    public double Alpha { get; }
    public double Beta { get; }

    /// <summary>Number of pairs with each score: index 0 = lost both … 4 = won both.</summary>
    public int[] Pentanomial { get; } = new int[5];
    public int Wins { get; private set; }
    public int Draws { get; private set; }
    public int Losses { get; private set; }

    public Sprt(double elo0 = 0, double elo1 = 10, double alpha = 0.05, double beta = 0.05)
    {
        if (elo1 <= elo0) throw new ArgumentException("elo1 must be above elo0.");
        Elo0 = elo0; Elo1 = elo1; Alpha = alpha; Beta = beta;
    }

    public int Pairs => Pentanomial.Sum();
    public int Games => Wins + Draws + Losses;

    /// <summary>Adds a pair of games: the new version's score in each (1, 0.5 or 0).</summary>
    public void AddPair(double first, double second)
    {
        foreach (var s in new[] { first, second })
        {
            if (s >= 1) Wins++; else if (s <= 0) Losses++; else Draws++;
        }
        Pentanomial[(int)Math.Round((first + second) * 2)]++;
    }

    /// <summary>Stop and say "better" once the LLR reaches this.</summary>
    public double UpperBound => Math.Log((1 - Beta) / Alpha);

    /// <summary>Stop and say "not better" once the LLR falls to this.</summary>
    public double LowerBound => Math.Log(Beta / (1 - Alpha));

    /// <summary>
    /// The log-likelihood ratio: how much more the results so far support "Elo1 better" than "only Elo0".
    /// Zero until there's some variation in the results.
    /// </summary>
    public double Llr
    {
        get
        {
            int n = Pairs;
            if (n < 2) return 0;
            // A small prior (half a pair at each score) keeps the variance sensible early on.
            double total = n + 2.5, mean = 0;
            var counts = new double[5];
            for (int i = 0; i < 5; i++) { counts[i] = Pentanomial[i] + 0.5; mean += counts[i] * i / 4.0; }
            mean /= total;
            double variance = 0;
            for (int i = 0; i < 5; i++) variance += counts[i] * Math.Pow(i / 4.0 - mean, 2);
            variance /= total;
            if (variance <= 1e-9) return 0;
            double s0 = Ratings.Expected(Elo0), s1 = Ratings.Expected(Elo1);
            return n * (s1 - s0) * (2 * mean - s0 - s1) / (2 * variance);
        }
    }

    public enum Outcome { Running, Better, NotBetter }

    public Outcome Result => Llr >= UpperBound ? Outcome.Better : Llr <= LowerBound ? Outcome.NotBetter : Outcome.Running;

    /// <summary>The new version's score (0 to 1) over all games so far.</summary>
    public double Score => Games == 0 ? 0.5 : (Wins + 0.5 * Draws) / Games;

    /// <summary>Elo difference estimate with a 95% margin, from the game results.</summary>
    public (double Diff, double Margin)? Elo => MatchStats.EloEstimate(Wins, Draws, Losses);

    /// <summary>How far the test has got towards a decision, as a percentage-free phrase.</summary>
    public string Progress =>
        $"LLR {Llr:0.00} (decides at {LowerBound:0.00} or {UpperBound:0.00})";

    /// <summary>A plain-English sentence about the result.</summary>
    public string Verdict(string newName, string oldName) => Result switch
    {
        Outcome.Better => $"{newName} is better than {oldName} (the test passed: at least {Elo0:0} Elo better, most likely about {Elo1:0} or more).",
        Outcome.NotBetter => Elo is { } e && e.Diff + e.Margin < 0
            ? $"{newName} is worse than {oldName} (about {-e.Diff:0} Elo weaker)."
            : $"{newName} is not better than {oldName}: about the same strength (any gain is smaller than {Elo1:0} Elo).",
        _ => $"Not decided yet after {Games} games: {newName} scored {Score * 100:0.0}%.",
    };
}
