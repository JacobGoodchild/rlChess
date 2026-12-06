namespace RlChess.Engine.Coach;

/// <summary>
/// One or two plain sentences for any reviewed move (the game review's "what happened here" box).
/// Good moves get a short note; bad ones reuse the Coach's detectors to say why.
/// </summary>
public static class MoveExplainer
{
    public static string Explain(Position before, Move move, ReviewedMove r, PositionEval eb, PositionEval? ea)
    {
        string san = Notation.ToSan(before, move);
        var after = before.Clone();
        after.MakeMove(move);
        string? best = eb.BestMove is Move b && b != move && before.IsLegal(b) ? Notation.ToSan(before, b) : null;
        string? second = eb.SecondMove is Move s && s != move && before.IsLegal(s) ? Notation.ToSan(before, s) : null;

        if (after.IsCheckmate) return $"{san} is checkmate. Game over!";
        if (r.Label == MoveLabel.Book) return $"{san} is a book move: a well-known opening move.";
        if (r.Label == MoveLabel.Best && before.GetLegalMoves().Count == 1) return $"{san} was the only legal move.";

        string? wins = WinsMaterial(before, eb, move);
        switch (r.Label)
        {
            case MoveLabel.Brilliant:
                return $"{san} is brilliant! It gives up material, but it's still the best move{(wins is null ? "" : $": {wins}")}.";
            case MoveLabel.Great:
                return $"{san} is a great move: the only good one here." +
                       (second is null ? "" : $" Anything else, like {second}, was much worse.");
            case MoveLabel.Best:
                return $"{san} is the best move." + (wins is null ? "" : $" It wins material: {wins}.") +
                       (eb.Score.Mate is int m && m > 1 ? $" It forces mate in {m}." : "");
            case MoveLabel.Excellent:
                return best is null ? $"{san} is excellent." : $"{san} is excellent: almost as good as {best}.";
            case MoveLabel.Good:
                return best is null ? $"{san} is good." : $"{san} is good, but {best} was a bit stronger.";
        }

        // Small slips: no story to tell, just the better move.
        if (r.Label == MoveLabel.Inaccuracy)
            return best is null ? $"{san} is an inaccuracy." : $"{san} is an inaccuracy. {best} was better.";

        // Mistake, miss, blunder: say why, as the Coach does.
        var d = Detector.Classify(before, move, eb, ea, r.Label);
        var f = new Finding
        {
            GameId = "", Played = san, Best = best, Label = r.Label, WinBefore = r.WinBefore, WinAfter = r.WinAfter, Detection = d,
            ThrewWin = r.WinBefore >= 70 && r.WinAfter <= 50,
        };
        string head = r.Label switch
        {
            MoveLabel.Inaccuracy => $"{san} is an inaccuracy.",
            MoveLabel.Mistake => $"{san} is a mistake.",
            MoveLabel.Miss => $"{san} is a miss.",
            _ => $"{san} is a blunder.",
        };
        string why = d.Cause is Leak.OpeningSlip or Leak.Endgame or Leak.Other or Leak.MissedChance
            ? Plain(r, best)
            : CoachText.Sentence(f, before, move, eb, ea);
        // The generic fallback already names the better move; otherwise add it.
        bool named = best is not null && why.Contains(best);
        return head + " " + why + (best is not null && !named ? $" Best was {best}." : "");
    }

    /// <summary>
    /// For lessons: why the learner's move isn't the answer, in a sentence or two, without giving the answer
    /// away. Says what goes wrong after THEIR move (what the opponent can take or do), when the detectors see it.
    /// </summary>
    public static string WhyNot(Position before, Move move, PositionEval eb, PositionEval? ea)
    {
        string san = Notation.ToSan(before, move);
        var after = before.Clone();
        after.MakeMove(move);
        var r = MoveReview.Classify(before, move, eb, ea);
        var d = Detector.Classify(before, move, eb, ea, r.Label);
        string? reply = ea?.BestMove is Move bm && after.IsLegal(bm) ? Notation.ToSan(after, bm) : null;
        switch (d.Cause)
        {
            case Leak.HungPiece or Leak.MissedThreat or Leak.TacticAgainst or Leak.LostMaterial or Leak.MatingAttack or Leak.PawnRace:
                var f = new Finding { GameId = "", Played = san, Best = null, Label = r.Label, WinBefore = r.WinBefore, WinAfter = r.WinAfter, Detection = d };
                return CoachText.Sentence(f, before, move, eb, ea).Replace(" was needed.", "").Replace(" Best was .", "");
        }
        if (eb.Score.Mate is int m && m > 0 && ea?.Score.Mate is not (< 0))
            return $"{san} lets them off the hook: there's a forced mate here. Look at every check.";
        if (r.Loss < GoodBelowForLessons)
            return $"{san} is a reasonable move, but it isn't the point of this position. There's something stronger.";
        if (r.WinAfter >= 60)
            return $"{san} keeps an edge, but it misses the shot: there's a move that wins much more.";
        return reply is null
            ? $"{san} doesn't work: it gives away your advantage."
            : $"{san} doesn't work: after {reply} you've lost your advantage.";
    }

    private const double GoodBelowForLessons = 5;

    /// <summary>When the detectors have no tactic to point at: what it did to the position, in words.</summary>
    private static string Plain(ReviewedMove r, string? best)
    {
        string what = r.Label == MoveLabel.Miss ? "They had just slipped up, and this let the chance go."
            : r.WinBefore >= 60 && r.WinAfter < 45 ? "It threw away your advantage."
            : r.WinAfter < 25 && r.WinBefore >= 35 ? "It left your position in serious trouble."
            : "It made your position noticeably worse.";
        return best is null ? what : $"{what} {best} was better.";
    }

    /// <summary>"Nxe5 dxe5 Qxd8" if the engine's line wins at least a minor piece's worth, else null.</summary>
    private static string? WinsMaterial(Position before, PositionEval eb, Move move)
    {
        if (eb.BestMove != move || eb.Line.Count == 0) return null;
        // Not counting the piece the move itself takes (taking back a piece isn't "winning material").
        int g = Board.LineGain(before, eb.Line) - (move.IsCapture ? Math.Max(0, Board.See(before, move)) : 0);
        return g >= 2 && g < 100 ? CoachText.SanLine(before, eb.Line, 3) : null;
    }
}
