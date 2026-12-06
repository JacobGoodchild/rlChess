namespace RlChess.Engine.Coach;

/// <summary>One leak: the mistakes of that kind, and what they cost.</summary>
public sealed record LeakSummary(Leak Leak, List<Finding> Findings, int GamesAnalysed)
{
    /// <summary>Win% given away, added up and divided by 100: roughly "games' worth of points" lost to it.</summary>
    public double Cost => Findings.Sum(f => f.Loss) / 100;
    public int Games => Findings.Select(f => f.GameId).Distinct().Count();
    public string Id => Leaks.Id(Leak);
}

/// <summary>Lost games grouped by what decided them.</summary>
public sealed record LossCause(string Id, string Title, List<AnalysedGame> Games, List<Finding> Moments);

public sealed record MotifCount(Motif Motif, bool Against, List<Finding> Findings)
{
    public string Id => Leaks.MotifId(Motif, Against);
}

/// <summary>Mistakes (and blunders) per move in different clock situations.</summary>
public sealed record TimeStats(int Timed, (int Moves, List<Finding> Mistakes) Low, (int Moves, List<Finding> Mistakes) NotLow,
    (int Moves, List<Finding> Mistakes) Instant, (int Moves, List<Finding> Mistakes) Thought, List<AnalysedGame> Timeouts)
{
    public static double Rate((int Moves, List<Finding> Mistakes) b) => b.Moves == 0 ? 0 : 100.0 * b.Mistakes.Count / b.Moves;
}

/// <summary>Mistakes per 100 moves in one clock situation.</summary>
public sealed record ClockRate(string Name, int Moves, List<Finding> Mistakes)
{
    public double Rate => Moves == 0 ? 0 : 100.0 * Mistakes.Count / Moves;
}

public sealed record OpeningRow(Color Color, string Name, List<AnalysedGame> Games)
{
    public double Score => Games.Count == 0 ? 0 : Games.Average(g => g.Info.Score);
    public double? AverageWin => Games.Where(g => g.OpeningWin is not null).Select(g => g.OpeningWin!.Value).DefaultIfEmpty(double.NaN).Average() is var a && double.IsNaN(a) ? null : a;
}

public sealed record WeekPoint(DateOnly WeekStart, int Games, double BlundersPerGame, double Accuracy, double FocusPerGame);

/// <summary>Everything on the Coach page, worked out from the analysed games (optionally one time class only).</summary>
public sealed class CoachReport
{
    public List<AnalysedGame> Games { get; private init; } = new();
    public int Wins => Games.Count(g => g.Info.Score == 1);
    public int Draws => Games.Count(g => g.Info.Score == 0.5);
    public int Losses => Games.Count(g => g.Info.Score == 0);
    public List<Finding> Findings { get; private init; } = new();
    /// <summary>The leaks by cost, biggest first ("other" last).</summary>
    public List<LeakSummary> Leaks { get; private init; } = new();
    /// <summary>The single biggest leak (the headline), or null with too little data.</summary>
    public LeakSummary? Focus => FocusLeak is Leak f ? LeakOf(f) : null;
    private Leak? FocusLeak { get; init; }

    /// <summary>
    /// Can this leak be the headline? Not "other" (nothing to act on), at least 2 mistakes, and "low on time"
    /// only if mistakes really are more frequent when low on time (otherwise late mistakes would be blamed on the clock).
    /// </summary>
    private static bool CanLead(LeakSummary l, TimeStats t) => l.Leak != Leak.Other && l.Findings.Count >= 2;

    /// <summary>Mistakes that threw away a winning position (80%+ down to equal or worse), whatever their cause.</summary>
    public List<Finding> ThrownWins => Findings.Where(f => f.ThrewWin).ToList();

    /// <summary>Openings with at least <see cref="MinOpeningGames"/> games (the rest is noise).</summary>
    public const int MinOpeningGames = 3;
    public List<LossCause> LossCauses { get; private init; } = new();
    public List<MotifCount> Motifs { get; private init; } = new();
    public TimeStats Time { get; private init; } = null!;
    public List<ClockRate> Clock { get; private init; } = new();
    public List<OpeningRow> Openings { get; private init; } = new();
    public List<AnalysedGame> HadWinning { get; private init; } = new();
    public List<AnalysedGame> HadLosing { get; private init; } = new();
    public int Converted => HadWinning.Count(g => g.Info.Score == 1);
    public int Saved => HadLosing.Count(g => g.Info.Score >= 0.5);
    public List<WeekPoint> Weeks { get; private init; } = new();
    public double Accuracy => Games.Count == 0 ? 0 : Games.Average(g => g.Accuracy);

    public LeakSummary LeakOf(Leak l) => Leaks.First(x => x.Leak == l);

    public static CoachReport Build(IEnumerable<AnalysedGame> all, TimeClass? only = null)
    {
        var games = all.Where(g => only is null || g.Info.TimeClass == only).OrderByDescending(g => g.When).ToList();
        var findings = games.SelectMany(g => g.Findings).ToList();

        // One main cause per mistake, so the leaks never double count.
        var leaks = Coach.Leaks.Causes
            .Select(l => new LeakSummary(l, findings.Where(f => f.Cause == l).ToList(), games.Count))
            .OrderBy(l => l.Leak == Leak.Other ? 1 : 0).ThenByDescending(l => l.Cost).ToList();

        // What decided each lost game.
        var causes = new Dictionary<string, LossCause>();
        foreach (var g in games.Where(g => g.Info.Score == 0))
        {
            var d = g.Decisive;
            string id, title;
            if (d is not null) { id = Coach.Leaks.Id(d.Cause); title = Coach.Leaks.Title(d.Cause); }
            else if (g.Info.LostOnTime) { id = "lost-on-time"; title = "Lost on time (no big mistake)"; }
            else { id = "slowly-outplayed"; title = "Slowly outplayed (no single big mistake)"; }
            if (!causes.TryGetValue(id, out var c)) causes[id] = c = new LossCause(id, title, new(), new());
            c.Games.Add(g);
            if (d is not null) c.Moments.Add(d);
        }

        var motifs = new List<MotifCount>();
        foreach (var against in new[] { true, false })
            foreach (var m in Enum.GetValues<Motif>().Where(m => m != Motif.None))
            {
                var list = findings.Where(f => f.Detection.Motif == m &&
                    (against ? f.Cause is Leak.TacticAgainst or Leak.MissedThreat : f.Cause == Leak.MissedTactic)).ToList();
                if (list.Count > 0) motifs.Add(new MotifCount(m, against, list));
            }

        var timed = games.Where(g => g.TimedMoves > 0).ToList();
        var timedFindings = timed.SelectMany(g => g.Findings).Where(f => f.ClockBefore is not null).ToList();
        int lowMoves = timed.Sum(g => g.LowTimeMoves), allTimed = timed.Sum(g => g.TimedMoves), instantMoves = timed.Sum(g => g.InstantMoves);
        var time = new TimeStats(allTimed,
            (lowMoves, timedFindings.Where(f => f.LowTime).ToList()),
            (allTimed - lowMoves, timedFindings.Where(f => !f.LowTime).ToList()),
            (instantMoves, timedFindings.Where(f => f.Instant).ToList()),
            (allTimed - instantMoves, timedFindings.Where(f => !f.Instant && f.Spent is not null).ToList()),
            games.Where(g => g.Info.LostOnTime).ToList());

        var openings = new List<OpeningRow>();
        foreach (var color in new[] { Color.White, Color.Black })
        {
            var groups = games.Where(g => g.Me == color && g.Opening is not null).GroupBy(g => Family(g.Opening!.Name)).ToList();
            openings.AddRange(groups.Where(x => x.Count() >= MinOpeningGames).Select(x => new OpeningRow(color, x.Key, x.ToList()))
                .OrderByDescending(o => o.Games.Count));
            var rest = groups.Where(x => x.Count() < MinOpeningGames).SelectMany(x => x).ToList();
            if (rest.Count > 0) openings.Add(new OpeningRow(color, "Other openings", rest));
        }

        var focus = leaks.FirstOrDefault(l => CanLead(l, time))?.Leak;
        var weeks = games.GroupBy(g => WeekStart(g.When))
            .OrderBy(x => x.Key)
            .Select(x => new WeekPoint(x.Key, x.Count(),
                x.Average(g => g.Findings.Count(f => f.IsBlunder)),
                x.Average(g => g.Accuracy),
                focus is null ? 0 : x.Average(g => g.Findings.Count(f => f.Cause == focus.Value))))
            .ToList();

        return new CoachReport
        {
            Games = games, Findings = findings, Leaks = leaks,
            LossCauses = causes.Values.OrderByDescending(c => c.Games.Count).ToList(),
            Motifs = motifs.OrderByDescending(m => m.Findings.Count).ToList(),
            Time = time, Openings = openings,
            Clock = ClockBuckets.Names.Select((name, i) => new ClockRate(name, timed.Sum(g => g.BucketMoves[i]),
                timedFindings.Where(f => f.ClockBucket == i).ToList())).ToList(),
            HadWinning = games.Where(g => g.MaxWin >= CoachThresholds.Winning).ToList(),
            HadLosing = games.Where(g => g.MinWin <= CoachThresholds.Losing).ToList(),
            Weeks = weeks,
            FocusLeak = focus,
        };
    }

    /// <summary>"Sicilian Defense: Najdorf Variation" → "Sicilian Defense".</summary>
    public static string Family(string name) => name.Split(':')[0].Trim();

    /// <summary>The Monday of the week (local time) a game ended in.</summary>
    public static DateOnly WeekStart(DateTime utc)
    {
        var d = DateOnly.FromDateTime(utc.ToLocalTime());
        int back = ((int)d.DayOfWeek + 6) % 7;
        return d.AddDays(-back);
    }
}

/// <summary>What each leak means, and one habit to fix it (shown with the #1 leak).</summary>
public static class LeakAdvice
{
    public static string Explain(Leak l) => l switch
    {
        Leak.HungPiece => "You moved a piece to a square where it could be taken for free, or moved away the piece that was guarding it. These are one-move losses: nothing deep, just a piece left loose.",
        Leak.MissedThreat => "Your opponent's last move set something up (an attack on a piece, or a mate), and your reply didn't deal with it. The danger was already on the board when it was your turn.",
        Leak.TacticAgainst => "Your move allowed a tactic: a fork, pin, skewer, discovered attack or a quick mate. The punishment needed one or two forcing moves to see.",
        Leak.MissedTactic => "You had a move that won material or forced mate, and played something else. Wins like these decide games at your level.",
        Leak.ThrewWin => "You reached clearly winning positions and then let them slip with one move. Converting is often about safety first: trade pieces, take away counterplay, don't rush.",
        Leak.LostMaterial => "After your move, the opponent had a short sequence of checks, captures or threats that won material. No single named pattern, but the danger was a few forcing moves deep.",
        Leak.MatingAttack => "Your move gave the opponent a forced mate: usually by opening lines to your king, moving its defenders away, or ignoring an attack that was building.",
        Leak.PawnRace => "In pawn endings, your king stepped out of reach of an enemy passed pawn (outside its \"square\"), and it ran through to promote.",
        Leak.MissedChance => "Your opponent had just made a mistake, and your reply gave the advantage straight back. Their mistakes are your best chances: these are points left on the table.",
        Leak.OpeningSlip => "Quiet mistakes in the first ten moves: no trick, but a move that gives the opponent a much better game (a pawn move that weakens you, a piece on a bad square, the queen out too early).",
        Leak.Endgame => "Mistakes in the endgame that aren't tactics: king too passive, pawn moves that can't be taken back, trading into a lost ending.",
        Leak.TimeTrouble => "A big share of your mistakes come when your clock is low. The fix is usually earlier in the game: spending less time on routine moves so you're not in a hurry later.",
        _ => "Mistakes the detectors couldn't put a name to: usually positional, or long tactics.",
    };

    public static string Habit(Leak l) => l switch
    {
        Leak.HungPiece => "Before you let go of a piece, look at the square it lands on and the square it left: can it be taken, and was it guarding anything?",
        Leak.MissedThreat => "Before every move, ask: what does their last move want to do? Look at what it attacks now, including checks.",
        Leak.TacticAgainst => "Before you move, check their forcing replies first: every check, every capture, every attack on your queen or rook.",
        Leak.MissedTactic => "On your turn, look at every check and capture you have before thinking about plans. Loose pieces and an exposed king are the clues.",
        Leak.ThrewWin => "When you're winning, ask \"what is their best counter-attack?\" before each move, and trade pieces when you can.",
        Leak.LostMaterial => "Before you move, play out their forcing replies in your head (checks, captures, threats) two moves deep. If one of them wins something, find another move.",
        Leak.MatingAttack => "When their pieces point at your king, count attackers and defenders before every move, and don't pull defenders away from it.",
        Leak.PawnRace => "In pawn endings, before every king move, draw the pawn's square in your head: stay inside it.",
        Leak.MissedChance => "After every opponent move, ask \"what did that just allow?\" Look for loose pieces and checks before your own plan.",
        Leak.OpeningSlip => "In the first ten moves: get your knights and bishops out, castle, and don't move the same piece twice without a reason. Look up the main line of your Openings card's worst opening once.",
        Leak.Endgame => "In endgames: activate your king first, push passed pawns, and think twice before trading into a pawn ending.",
        Leak.TimeTrouble => "Play the opening and obvious recaptures quickly, and keep at least a third of your time for the last 20 moves.",
        _ => "Replay these moments and compare your move with the better one; look for the idea, not just the move.",
    };
}
