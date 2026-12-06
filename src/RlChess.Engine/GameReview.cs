namespace RlChess.Engine;

/// <summary>A finished game review: the engine's view of every position, and every move labelled.</summary>
public sealed class GameReviewResult
{
    public required string Engine { get; init; }
    /// <summary>One per position (start position first), from the side to move's point of view.</summary>
    public required List<PositionEval> Evals { get; init; }
    public required List<ReviewedMove> Moves { get; init; }
    /// <summary>White's win% at each position (for the graph).</summary>
    public required List<double> WhiteWin { get; init; }
    public double WhiteAccuracy { get; init; }
    public double BlackAccuracy { get; init; }

    public int Count(Color c, MoveLabel l) => Moves.Count(m => m.Mover == c && m.Label == l);

    /// <summary>The score at a position from White's point of view.</summary>
    public EvalScore WhiteScore(Game game, int ply) => Evals[ply].Score.ForWhite(game.PositionAt(ply).SideToMove);
}

/// <summary>Runs a game review: analyses each position in turn, then labels the moves (website and console Arena).</summary>
public static class GameReviewer
{
    /// <param name="progress">Called with (positions done, total) as it goes.</param>
    public static async Task<GameReviewResult> Run(Game game, IAnalysisEngine engine, AnalysisLimit limit, OpeningBook? book,
        Action<int, int> progress, CancellationToken cancellationToken)
    {
        int n = game.Moves.Count;
        var evals = new List<PositionEval>(n + 1);
        var position = Position.FromFen(game.StartFen);
        for (int ply = 0; ply <= n; ply++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress(ply, n + 1);
            evals.Add(await engine.AnalyseAsync(position, limit, null, cancellationToken));
            await Task.Yield();
            if (ply < n) position.MakeMove(game.Moves[ply]);
        }
        // Second look: when the engine's own first choice was played but the search after it scores the
        // position much lower, the two searches disagree (one of them missed something, e.g. a sacrifice that
        // mates a few moves later). Look again, deeper, before blaming the move.
        var deeper = limit with
        {
            Depth = limit.Depth is int d ? d + 6 : null,
            Time = limit.Time is TimeSpan t ? t * 3 : null,
            Nodes = limit.Nodes is long nd ? nd * 4 : null,
        };
        position = Position.FromFen(game.StartFen);
        for (int ply = 0; ply < n; ply++)
        {
            var move = game.Moves[ply];
            position.MakeMove(move);
            if (evals[ply].BestMove != move || position.GetResult().IsOver) continue;
            double drop = evals[ply].Score.WinPercent - (100 - evals[ply + 1].Score.WinPercent);
            if (drop < MoveReview.GoodBelow) continue;
            cancellationToken.ThrowIfCancellationRequested();
            evals[ply + 1] = await engine.AnalyseAsync(position, deeper, null, cancellationToken);
            await Task.Yield();
        }

        int bookPlies = book?.BookPlies(game) ?? 0;
        var moves = new List<ReviewedMove>(n);
        position = Position.FromFen(game.StartFen);
        for (int ply = 0; ply < n; ply++)
        {
            var last = ply > 0 ? moves[ply - 1].Label : MoveLabel.None;
            moves.Add(MoveReview.Classify(position, game.Moves[ply], evals[ply], evals[ply + 1], isBook: ply < bookPlies, opponentLastLabel: last));
            position.MakeMove(game.Moves[ply]);
        }

        var whiteWin = new List<double>(n + 1);
        position = Position.FromFen(game.StartFen);
        for (int ply = 0; ply <= n; ply++)
        {
            double w = evals[ply].Score.WinPercent;
            whiteWin.Add(position.SideToMove == Color.White ? w : 100 - w);
            if (ply < n) position.MakeMove(game.Moves[ply]);
        }
        // A game decided by resignation, time, etc. keeps the engine's view of the final position.

        return new GameReviewResult
        {
            Engine = engine.Name,
            Evals = evals,
            Moves = moves,
            WhiteWin = whiteWin,
            WhiteAccuracy = MoveReview.GameAccuracy(whiteWin, moves, Color.White),
            BlackAccuracy = MoveReview.GameAccuracy(whiteWin, moves, Color.Black),
        };
    }
}

/// <summary>One of a bot's worst moves, found by reviewing its games.</summary>
/// <param name="GameNumber">Which game (as numbered in the match).</param>
/// <param name="Ply">Half-moves played before this move (0 = the first move).</param>
public sealed record BotMistake(int GameNumber, Game Game, int Ply, string MoveText, string Played, string? Better, MoveLabel Label, double Loss);

/// <summary>"Where did my bot go wrong?": the worst moves a bot made across reviewed games.</summary>
public static class BotMistakes
{
    /// <param name="games">Each reviewed game, with the colour the bot played.</param>
    public static List<BotMistake> Find(IEnumerable<(int Number, Game Game, Color Bot, GameReviewResult Review)> games, int max = 15)
    {
        var list = new List<BotMistake>();
        foreach (var (number, game, bot, review) in games)
        {
            var p = Position.FromFen(game.StartFen);
            for (int ply = 0; ply < game.Moves.Count && ply < review.Moves.Count; ply++)
            {
                var m = review.Moves[ply];
                if (m.Mover == bot && m.Label is MoveLabel.Inaccuracy or MoveLabel.Mistake or MoveLabel.Miss or MoveLabel.Blunder)
                {
                    string num = p.SideToMove == Color.White ? $"{p.FullmoveNumber}." : $"{p.FullmoveNumber}...";
                    string played = Notation.ToSan(p, game.Moves[ply]);
                    string? better = review.Evals[ply].BestMove is Move b && b != game.Moves[ply] && p.IsLegal(b) ? Notation.ToSan(p, b) : null;
                    list.Add(new BotMistake(number, game, ply, num, played, better, m.Label, m.Loss));
                }
                p.MakeMove(game.Moves[ply]);
            }
        }
        return list.OrderByDescending(x => x.Loss).Take(max).ToList();
    }

    /// <summary>Counts of each label and the average accuracy for the bot over the reviewed games.</summary>
    public static (Dictionary<MoveLabel, int> Counts, double Accuracy) Summary(IEnumerable<(Color Bot, GameReviewResult Review)> games)
    {
        var counts = new Dictionary<MoveLabel, int>();
        var accs = new List<double>();
        foreach (var (bot, r) in games)
        {
            foreach (var m in r.Moves.Where(m => m.Mover == bot)) counts[m.Label] = counts.GetValueOrDefault(m.Label) + 1;
            accs.Add(bot == Color.White ? r.WhiteAccuracy : r.BlackAccuracy);
        }
        return (counts, accs.Count == 0 ? 0 : accs.Average());
    }
}
