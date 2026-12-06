namespace RlChess.Engine.Lessons;

/// <summary>
/// Checks lesson content without an engine: every position is legal, every move can be played,
/// every claimed mate is a mate, arrows and marks name real squares. (The Arena's <c>lessons</c>
/// command adds the Stockfish checks: answers really are best, and clearly better than the rest.)
/// </summary>
public static class LessonCheck
{
    public static List<string> Problems(Lesson lesson)
    {
        var problems = new List<string>();
        void Add(int i, string what) => problems.Add($"{lesson.Id} step {i + 1}: {what}");

        if (lesson.Steps.Count == 0) problems.Add($"{lesson.Id}: no steps");
        if (lesson.Band is < 0 or > 4) problems.Add($"{lesson.Id}: band must be 0–4");
        if (!lesson.Steps.Any(s => s.Kind == StepKind.Recap)) problems.Add($"{lesson.Id}: no recap step");

        Position? current = null;
        for (int i = 0; i < lesson.Steps.Count; i++)
        {
            var s = lesson.Steps[i];
            if (string.IsNullOrWhiteSpace(s.Text)) Add(i, "no text");
            if (s.Fen is { } fen)
            {
                if (LegalityProblem(fen) is { } why) { Add(i, why); current = null; continue; }
                current = Position.FromFen(fen);
            }
            if (s.Kind == StepKind.Recap) continue;
            if (current is null) { Add(i, "no position (give a fen)"); continue; }

            foreach (var a in s.Arrows) if (!Arrow.TryParse(a, out _)) Add(i, $"bad arrow '{a}'");
            foreach (var m in s.Marks) if (Square.Parse(m.TrimEnd('!')) < 0) Add(i, $"bad mark '{m}'");
            if (s.Orient is not (null or "white" or "black")) Add(i, $"orient must be white or black");

            if (s.Kind == StepKind.Show && s.Moves.Count == 0) Add(i, "a show step needs moves");
            if (s.Kind == StepKind.Show && s.Notes.Count > 0 && s.Notes.Count != s.Moves.Count) Add(i, "notes must match the moves one for one");
            if (s.Kind == StepKind.Try && s.Moves.Count == 0) Add(i, "a try step needs the solution in moves");
            if (s.Kind == StepKind.Try && s.Moves.Count % 2 == 0) Add(i, "a try line must end with the learner's move");

            var p = current.Clone();
            bool ok = true;
            for (int k = 0; k < s.Moves.Count; k++)
            {
                if (!Notation.TryParseSan(p, s.Moves[k], out var mv)) { Add(i, $"move {k + 1} '{s.Moves[k]}' isn't legal here ({p.ToFen()})"); ok = false; break; }
                if (Notation.ToSan(p, mv) != s.Moves[k].TrimEnd('!', '?')) Add(i, $"write '{s.Moves[k]}' as '{Notation.ToSan(p, mv)}'");
                p.MakeMove(mv);
            }
            if (s.Kind == StepKind.Try)
            {
                foreach (var alt in s.Accept)
                    if (!Notation.TryParseSan(current, alt, out _)) Add(i, $"accepted move '{alt}' isn't legal");
            }
            if (ok && s.Mate && !p.IsCheckmate) Add(i, "claims mate, but the line doesn't end in checkmate");
            if (s.Kind is StepKind.Show or StepKind.Try) current = ok ? p : null;
        }
        return problems;
    }

    /// <summary>Why a FEN isn't a legal, sensible position (null if it is).</summary>
    public static string? LegalityProblem(string fen)
    {
        Position p;
        try { p = Position.FromFen(fen); }
        catch (Exception e) when (e is FormatException or ArgumentException or IndexOutOfRangeException) { return $"bad FEN '{fen}': {e.Message}"; }
        foreach (var c in new[] { Color.White, Color.Black })
        {
            if (p.Count(PieceType.King.Of(c)) != 1) return $"{c} must have exactly one king ({fen})";
            if (p.Count(PieceType.Pawn.Of(c)) > 8) return $"{c} has more than 8 pawns ({fen})";
        }
        for (int sq = 0; sq < 64; sq++)
            if (p[sq].Type() == PieceType.Pawn && Square.Rank(sq) is 0 or 7) return $"a pawn on the first or last rank ({fen})";
        var other = p.SideToMove.Opponent();
        if (p.IsSquareAttacked(p.KingSquare(other), p.SideToMove)) return $"the side not to move is in check ({fen})";
        if (!p.GetLegalMoves().Any() && !p.IsCheckmate) { /* stalemate positions are allowed (the lesson may be about stalemate) */ }
        return null;
    }
}
