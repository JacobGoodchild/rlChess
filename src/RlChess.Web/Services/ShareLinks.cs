using RlChess.Engine;
using ChessGame = RlChess.Engine.Game;

namespace RlChess.Web.Services;

/// <summary>
/// Links that open a game or position on the Play page, e.g.
/// <c>…/rlChess/?m=e2e4.e7e5.g1f3&amp;w=You&amp;b=Random&amp;ply=3</c>.
/// Moves are UCI joined with dots; <c>fen</c> is only included for a non-standard start; a result
/// that the moves don't show by themselves (resignation, time out, ...) is kept in <c>r</c> and <c>end</c>.
/// </summary>
public static class ShareLinks
{
    public static string Build(string baseUri, ChessGame game, string? white, string? black, int? ply)
    {
        var q = new List<string>();
        if (game.StartFen != Position.StartFen) q.Add("fen=" + Uri.EscapeDataString(game.StartFen));
        if (game.Moves.Count > 0) q.Add("m=" + string.Join(".", game.Moves.Select(m => m.ToUci())));
        if (!string.IsNullOrWhiteSpace(white)) q.Add("w=" + Uri.EscapeDataString(white));
        if (!string.IsNullOrWhiteSpace(black)) q.Add("b=" + Uri.EscapeDataString(black));
        if (ply is int p && p != game.Moves.Count) q.Add("ply=" + p);
        var replay = new ChessGame(game.StartFen, recordSan: false);
        foreach (var m in game.Moves) replay.Play(m);
        if (game.IsOver && game.Result != replay.Result)
        {
            q.Add("r=" + Uri.EscapeDataString(game.Result.ToPgnString()));
            q.Add("end=" + game.Result.Reason);
        }
        if (q.Count == 0) q.Add("fen=" + Uri.EscapeDataString(game.StartFen));
        return baseUri + "?" + string.Join("&", q);
    }

    /// <summary>The game in a link, or null if the link has none (or it can't be read).</summary>
    public static ReviewRequest? Parse(string uri)
    {
        int qi = uri.IndexOf('?');
        if (qi < 0) return null;
        var args = uri[(qi + 1)..].Split('#')[0].Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(kv => kv.Split('=', 2))
            .ToDictionary(kv => kv[0], kv => kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "");
        if (!args.ContainsKey("m") && !args.ContainsKey("fen")) return null;
        try
        {
            var game = new ChessGame(args.GetValueOrDefault("fen") is { Length: > 0 } f ? f : null);
            foreach (var text in (args.GetValueOrDefault("m") ?? "").Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                if (game.IsOver || !Notation.TryParseUci(game.Position, text, out var move)) break;
                game.Play(move);
            }
            if (!game.IsOver && args.GetValueOrDefault("r") is { } r && Enum.TryParse<GameEndReason>(args.GetValueOrDefault("end"), out var reason))
            {
                game.End(r switch
                {
                    "1-0" => GameResult.Win(Color.White, reason),
                    "0-1" => GameResult.Win(Color.Black, reason),
                    _ => GameResult.Draw(reason),
                });
            }
            int? ply = int.TryParse(args.GetValueOrDefault("ply"), out var p) ? Math.Clamp(p, 0, game.Moves.Count) : null;
            return new ReviewRequest(game, args.GetValueOrDefault("w") ?? "White", args.GetValueOrDefault("b") ?? "Black",
                game.Moves.Count == 0 ? "Shared position" : "Shared game", ply);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
