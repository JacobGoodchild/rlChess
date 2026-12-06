namespace RlChess.Engine.Coach;

/// <summary>
/// The coach's sentences: short and factual, built only from what happened on the board and
/// Stockfish's lines. No praise, no guessing: when the detectors don't know, it just says what was better.
/// </summary>
public static class CoachText
{
    public static string Sentence(Finding f, Position before, Game game, int ply, PositionEval eb, PositionEval? ea) =>
        Sentence(f, before, game.Moves[ply], eb, ea);

    public static string Sentence(Finding f, Position before, Move played, PositionEval eb, PositionEval? ea)
    {
        var d = f.Detection;
        var after = before.Clone();
        after.MakeMove(played);
        string piece = Board.PieceName(d.PieceLost);
        string sq = d.Square >= 0 ? Square.Name(d.Square) : "";
        string punish = d.Punish is Move pm && after.IsLegal(pm) ? Notation.ToSan(after, pm) : "";
        string evalBefore = eb.Score.ToString();
        string evalAfter = ea is null ? "" : ea.Score.Negate().ToString();

        string main = d.Cause switch
        {
            Leak.HungPiece when d.Square == played.To =>
                $"You played {f.Played}, but the {piece} on {sq} could simply be taken: {punish} won it.",
            Leak.HungPiece =>
                $"After {f.Played} your {piece} on {sq} was left without enough defence, and {punish} won it.",
            Leak.MissedThreat when d.PieceLost == PieceType.King =>
                $"They were threatening {ThreatSan(before, d)}{MotifNote(d.Motif)}. {f.Played} didn't stop it.",
            Leak.MissedThreat =>
                $"Your {piece} on {sq} was already attacked ({ThreatSan(before, d)} was coming). {f.Played} didn't deal with it, and {punish} won it.",
            Leak.TacticAgainst when d.Motif is Motif.Mate or Motif.BackRankMate =>
                $"{f.Played} allowed a {Tactics.Name(d.Motif)}: {SanLine(after, ea?.Line ?? [], 2 * Math.Max(1, ea?.Score.Mate ?? 1) - 1)}.",
            Leak.TacticAgainst =>
                $"{f.Played} allowed a {Tactics.Name(d.Motif)}: {SanLine(after, ea?.Line ?? [], 3)}{(d.PieceLost != PieceType.None ? $" wins your {piece}" : "")}.",
            Leak.LostMaterial =>
                $"{f.Played} let them win material by force: {SanLine(after, ea?.Line ?? [], UpToLoss(ea?.Line, d.Square))}{(d.PieceLost != PieceType.None ? $" (your {piece} goes)" : "")}.",
            Leak.MatingAttack =>
                $"{f.Played} let them start a forced mate (mate in {ea?.Score.Mate}): {SanLine(after, ea?.Line ?? [], 3)}…",
            Leak.PawnRace =>
                $"{f.Played} let the pawn on {sq} run: your king can no longer catch it. {f.Best} was {(f.Best is null ? "needed" : "the move")}.",
            Leak.MissedChance =>
                $"They had just made a mistake, and {f.Played} let it go ({evalBefore} before, {evalAfter} after). {f.Best} kept the advantage.",
            Leak.Endgame =>
                $"Endgame slip: {f.Played} ({evalBefore} before, {evalAfter} after). {f.Best} was better.",
            Leak.OpeningSlip =>
                $"Opening slip: {f.Played} ({evalBefore} before, {evalAfter} after) handed over the opening. {f.Best} was better.",
            Leak.MissedTactic when eb.Score.Mate is int m && m > 0 =>
                $"You had {f.Best}{MotifNote(d.Motif)}, which forces mate in {m}. You played {f.Played} instead.",
            Leak.MissedTactic =>
                $"You had {f.Best}{MotifNote(d.Motif)}, which wins material: {SanLine(before, eb.Line, 3)}. You played {f.Played} instead.",
            _ => f.Best is { } best
                ? $"{f.Played} was {Article(f.Label)}; {best} was better ({evalBefore} before, {evalAfter} after your move)."
                : $"{f.Played} was {Article(f.Label)} ({evalBefore} before, {evalAfter} after your move).",
        };

        var extras = new List<string>();
        if (f.ThrewWin) extras.Add($"You were winning ({evalBefore}) and this let it go ({evalAfter}).");
        if (f.LowTime && f.ClockBefore is { } clock) extras.Add($"You had {Clock(clock)} left.");
        else if (f.Instant) extras.Add("You played it in under 2 seconds.");
        return extras.Count == 0 ? main : main + " " + string.Join(" ", extras);
    }

    private static string MotifNote(Motif m) => m == Motif.None ? "" : $" ({Tactics.Name(m)})";

    private static string ThreatSan(Position before, Detection d)
    {
        if (d.Threat is not Move t || Board.NullMove(before) is not { } them || !them.IsLegal(t)) return "a threat";
        return Notation.ToSan(them, t);
    }

    private static string Article(MoveLabel l) => l switch
    {
        MoveLabel.Blunder => "a blunder", MoveLabel.Mistake => "a mistake", MoveLabel.Miss => "a missed chance",
        MoveLabel.Inaccuracy => "an inaccuracy", _ => "not the best",
    };

    /// <summary>"1:05" or "8.2 s".</summary>
    public static string Clock(TimeSpan t) => t.TotalSeconds < 20 ? $"{t.TotalSeconds:0.0} s" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    /// <summary>The first <paramref name="max"/> moves of a line in SAN, e.g. "Nf5+ Kd7 Nxg7".</summary>
    public static string SanLine(Position start, IReadOnlyList<Move> line, int max)
    {
        var p = start.Clone();
        var parts = new List<string>();
        for (int i = 0; i < line.Count && i < max; i++)
        {
            if (!p.IsLegal(line[i])) break;
            parts.Add(Notation.ToSan(p, line[i]));
            p.MakeMove(line[i]);
        }
        return string.Join(' ', parts);
    }

    /// <summary>How much of a line to show: at least 4 half-moves, up to the capture on the lost piece's square (at most 10).</summary>
    private static int UpToLoss(IReadOnlyList<Move>? line, int square)
    {
        if (line is null || square < 0) return 4;
        for (int i = 0; i < line.Count && i < 10; i += 2)
            if (line[i].To == square && line[i].IsCapture) return Math.Max(4, i + 1);
        return 4;
    }
}
