using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using RlChess.Engine;
using RlChess.Engine.Players;
using RlChess.Players;

/// <summary>
/// "lichess": runs one of your bots as a lichess BOT account, so it plays real people (and other bots)
/// and gets a real lichess rating. It uses lichess's Bot API:
///   https://lichess.org/api#tag/Bot
/// One-time setup (see README, "Your bot on lichess"):
///   1. Make a NEW lichess account for the bot (it must not have played any games).
///   2. Create an API token for it with the "bot:play" permission: https://lichess.org/account/oauth/token
///   3. Put the token in the LICHESS_TOKEN environment variable (or a file: --token-file).
///   4. Turn the account into a bot account (once, can't be undone):  lichess --upgrade
/// Then:  lichess --bot minimax:3
/// </summary>
static class LichessCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? botSpec = null, tokenFile = null, baseUrl = "https://lichess.org", pgnPath = "lichess-games.pgn";
        bool upgrade = false, acceptRated = true, challengeBots = false;
        var speeds = new HashSet<string> { "blitz", "rapid", "classical", "correspondence" };
        int maxGames = 1;
        TimeSpan? duration = null;
        string challengeClock = "300+3";
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--bot": botSpec = Next(); break;
                case "--token-file": tokenFile = Next(); break;
                case "--upgrade": upgrade = true; break;
                case "--casual-only": acceptRated = false; break;
                case "--speeds": speeds = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(); break;
                case "--max-games": maxGames = Math.Max(1, int.Parse(Next())); break;
                case "--challenge-bots": challengeBots = true; break;
                case "--challenge-clock": challengeClock = Next(); break;
                case "--minutes": duration = TimeSpan.FromMinutes(double.Parse(Next())); break;
                case "--pgn": pgnPath = Next(); break;
                case "--server": baseUrl = Next().TrimEnd('/'); break; // for testing against a fake server
                default: Console.Error.WriteLine($"Unknown lichess option '{args[i]}'."); return 1;
            }
        }

        string? token = tokenFile is not null ? File.ReadAllText(tokenFile).Trim() : Environment.GetEnvironmentVariable("LICHESS_TOKEN")?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            Console.Error.WriteLine("""
                No lichess token. Make one for your bot's account at https://lichess.org/account/oauth/token
                (tick "Play games with the bot API"), then either:
                  export LICHESS_TOKEN=lip_xxxxxxxx        (Linux/Mac)
                  $env:LICHESS_TOKEN="lip_xxxxxxxx"        (Windows PowerShell)
                or save it in a file and pass --token-file <file>. Never commit the token to GitHub.
                """);
            return 1;
        }

        using var http = new HttpClient { BaseAddress = new Uri(baseUrl + "/"), Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("rlChess-bot/1.0");
        var api = new LichessApi(http);

        var account = await api.GetJsonAsync("api/account");
        if (account is null) { Console.Error.WriteLine("Couldn't read the account: is the token right?"); return 1; }
        string username = account.Value.GetProperty("username").GetString()!;
        bool isBot = account.Value.TryGetProperty("title", out var title) && title.GetString() == "BOT";

        if (upgrade)
        {
            if (isBot) { Console.WriteLine($"{username} is already a bot account."); return 0; }
            var (ok, body) = await api.PostAsync("api/bot/account/upgrade");
            Console.WriteLine(ok
                ? $"{username} is now a lichess BOT account. Start it with:  lichess --bot <your bot>"
                : $"Lichess refused the upgrade: {body}\n(Only accounts that have never played a game can become bots.)");
            return ok ? 0 : 1;
        }
        if (!isBot)
        {
            Console.Error.WriteLine($"{username} isn't a bot account yet. Run once:  lichess --upgrade   (needs a fresh account with no games)");
            return 1;
        }
        if (botSpec is null) { Console.Error.WriteLine("Which bot? e.g.  lichess --bot minimax:3"); return 1; }
        if (!PlayerRegistry.TryParse(botSpec, out var entry, out var level, out var err)) { Console.Error.WriteLine(err); return 1; }
        if (entry.Category == PlayerCategory.Reference)
        {
            Console.Error.WriteLine("Lichess bots should be your own engine, so Stockfish can't be used here.");
            return 1;
        }

        var bot = new LichessBot(api, username, () => entry.CreatePlayer(level), entry.Label(level))
        {
            Speeds = speeds, AcceptRated = acceptRated, MaxGames = maxGames, PgnPath = pgnPath,
        };
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Console.WriteLine("Stopping after the current games... (Ctrl+C again to quit now)"); bot.StopAccepting = true; if (bot.ActiveGames == 0) cts.Cancel(); };
        if (duration is { } d) _ = Task.Delay(d).ContinueWith(_ => { Console.WriteLine("Time's up: finishing the current games."); bot.StopAccepting = true; if (bot.ActiveGames == 0) cts.Cancel(); });
        bot.Idle += () => { if (bot.StopAccepting) cts.Cancel(); };

        Console.WriteLine($"Playing on lichess as {username} with {entry.Label(level)}. Watch: {baseUrl}/@/{username}/tv");
        Console.WriteLine($"Accepting {(acceptRated ? "rated and casual" : "casual")} {string.Join("/", speeds)} challenges, standard chess, up to {maxGames} at once. Ctrl+C to stop.");
        if (challengeBots) _ = bot.ChallengeBotsLoopAsync(challengeClock, cts.Token);
        try { await bot.RunAsync(cts.Token); }
        catch (OperationCanceledException) { }
        Console.WriteLine($"Stopped. {bot.Summary}");
        return 0;
    }
}

/// <summary>Thin wrapper around the lichess HTTP API: JSON requests and newline-delimited JSON streams.</summary>
sealed class LichessApi(HttpClient http)
{
    public async Task<JsonElement?> GetJsonAsync(string path)
    {
        using var r = await http.GetAsync(path);
        if (!r.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    public async Task<(bool Ok, string Body)> PostAsync(string path, Dictionary<string, string>? form = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var r = await http.PostAsync(path, form is null ? null : new FormUrlEncodedContent(form));
            string body = await r.Content.ReadAsStringAsync();
            if ((int)r.StatusCode == 429 && attempt < 2) { await Task.Delay(TimeSpan.FromSeconds(60)); continue; } // rate limited: lichess asks for a minute's wait
            return (r.IsSuccessStatusCode, body);
        }
    }

    /// <summary>Reads a stream of JSON lines until it ends or is cancelled. Empty lines are keep-alives.</summary>
    public async IAsyncEnumerable<JsonElement> StreamAsync(string path, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var r = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        r.EnsureSuccessStatusCode();
        using var stream = await r.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) yield break;
            if (line.Trim().Length == 0) continue;
            JsonElement element;
            try { using var doc = JsonDocument.Parse(line); element = doc.RootElement.Clone(); }
            catch (JsonException) { continue; }
            yield return element;
        }
    }
}

/// <summary>Listens for challenges, accepts the suitable ones, and plays each game with a fresh copy of the bot.</summary>
sealed class LichessBot(LichessApi api, string username, Func<IPlayer> createPlayer, string botName)
{
    public HashSet<string> Speeds { get; init; } = ["blitz", "rapid", "classical"];
    public bool AcceptRated { get; init; } = true;
    public int MaxGames { get; init; } = 1;
    public string? PgnPath { get; init; }
    public volatile bool StopAccepting;
    public event Action? Idle;

    private readonly ConcurrentDictionary<string, Task> _games = new();
    private int _wins, _draws, _losses;
    public int ActiveGames => _games.Count;
    public string Summary => $"Results this session: {_wins} wins, {_draws} draws, {_losses} losses.";

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var ev in api.StreamAsync("api/stream/event", ct))
                    await HandleEventAsync(ev, ct);
            }
            catch (Exception e) when (e is HttpRequestException or IOException && !ct.IsCancellationRequested)
            {
                Console.WriteLine($"Connection to lichess dropped ({e.Message}); reconnecting in 10 s.");
            }
            if (!ct.IsCancellationRequested) await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }
    }

    private async Task HandleEventAsync(JsonElement ev, CancellationToken ct)
    {
        string type = ev.GetProperty("type").GetString() ?? "";
        if (type == "challenge")
        {
            var c = ev.GetProperty("challenge");
            string id = c.GetProperty("id").GetString()!;
            string challenger = c.TryGetProperty("challenger", out var ch) && ch.ValueKind == JsonValueKind.Object ? ch.GetProperty("name").GetString() ?? "?" : "?";
            if (string.Equals(challenger, username, StringComparison.OrdinalIgnoreCase)) return; // our own outgoing challenge
            string? reason = DeclineReason(c);
            if (reason is null)
            {
                Console.WriteLine($"Accepting challenge {id} from {challenger}.");
                await api.PostAsync($"api/challenge/{id}/accept");
            }
            else
            {
                Console.WriteLine($"Declining challenge {id} from {challenger} ({reason}).");
                await api.PostAsync($"api/challenge/{id}/decline", new() { ["reason"] = reason });
            }
        }
        else if (type == "gameStart")
        {
            var g = ev.GetProperty("game");
            string id = (g.TryGetProperty("gameId", out var gid) ? gid : g.GetProperty("id")).GetString()!;
            if (_games.ContainsKey(id)) return;
            _games[id] = Task.Run(async () =>
            {
                try { await PlayGameAsync(id, ct); }
                catch (Exception e) when (e is not OperationCanceledException) { Console.WriteLine($"Game {id}: {e.Message}"); }
                finally { _games.TryRemove(id, out _); if (_games.IsEmpty) Idle?.Invoke(); }
            }, ct);
        }
    }

    /// <summary>Null to accept; otherwise one of lichess's decline reasons.</summary>
    private string? DeclineReason(JsonElement c)
    {
        if (StopAccepting) return "later";
        if (_games.Count >= MaxGames) return "later";
        string variant = c.GetProperty("variant").GetProperty("key").GetString() ?? "";
        if (variant is not ("standard" or "fromPosition")) return "standard";
        string speed = c.TryGetProperty("speed", out var s) ? s.GetString() ?? "" : "";
        if (!Speeds.Contains(speed)) return speed == "bullet" || speed == "ultraBullet" ? "tooFast" : speed == "correspondence" ? "timeControl" : "timeControl";
        bool rated = c.TryGetProperty("rated", out var r) && r.ValueKind == JsonValueKind.True;
        if (rated && !AcceptRated) return "casual";
        return null;
    }

    private async Task PlayGameAsync(string gameId, CancellationToken ct)
    {
        var player = createPlayer();
        try
        {
            Color? us = null;
            string initialFen = Position.StartFen;
            string white = "?", black = "?";
            int lastPlayedCount = -1;
            Console.WriteLine($"Game {gameId} started: https://lichess.org/{gameId}");
            await foreach (var ev in api.StreamAsync($"api/bot/game/stream/{gameId}", ct))
            {
                string type = ev.GetProperty("type").GetString() ?? "";
                JsonElement state;
                if (type == "gameFull")
                {
                    white = PlayerName(ev, "white"); black = PlayerName(ev, "black");
                    us = string.Equals(PlayerId(ev, "white"), username, StringComparison.OrdinalIgnoreCase) ? Color.White : Color.Black;
                    if (ev.TryGetProperty("initialFen", out var f) && f.GetString() is { } fen && fen != "startpos") initialFen = fen;
                    Console.WriteLine($"Game {gameId}: {white} vs {black}, we're {us}.");
                    await api.PostAsync($"api/bot/game/{gameId}/chat", new() { ["room"] = "player", ["text"] = $"Hi! I'm {botName}, an rlChess bot. Good luck!" });
                    state = ev.GetProperty("state");
                }
                else if (type == "gameState") state = ev;
                else continue;

                string status = state.TryGetProperty("status", out var st) ? st.GetString() ?? "started" : "started";
                string moves = state.TryGetProperty("moves", out var mv) ? mv.GetString() ?? "" : "";
                var game = Replay(initialFen, moves);
                if (status is not ("started" or "created"))
                {
                    Finish(gameId, state, status, us, white, black, game);
                    return;
                }
                if (us is null || game.IsOver || game.SideToMove != us) continue;
                int count = game.Moves.Count;
                if (count == lastPlayedCount) continue; // already answered this position
                lastPlayedCount = count;

                var position = game.Position.Clone();
                var move = await Task.Run(() => player.ChooseMove(position), ct);
                if (!game.Position.IsLegal(move))
                {
                    Console.WriteLine($"Game {gameId}: the bot chose an illegal move ({move}); resigning.");
                    await api.PostAsync($"api/bot/game/{gameId}/resign");
                    return;
                }
                var (ok, body) = await api.PostAsync($"api/bot/game/{gameId}/move/{move.ToUci()}");
                if (!ok) Console.WriteLine($"Game {gameId}: lichess didn't take {move.ToUci()}: {body}");
            }
        }
        finally { Shared.Dispose(player); }
    }

    private static string PlayerName(JsonElement full, string side)
    {
        var p = full.GetProperty(side);
        string name = p.TryGetProperty("name", out var n) ? n.GetString() ?? "?" : p.TryGetProperty("aiLevel", out var ai) ? $"lichess AI level {ai}" : "?";
        if (p.TryGetProperty("rating", out var r)) name += $" ({r})";
        return name;
    }

    private static string? PlayerId(JsonElement full, string side) =>
        full.GetProperty(side).TryGetProperty("id", out var id) ? id.GetString() : null;

    /// <summary>The game so far, rebuilt from lichess's list of moves in UCI ("e2e4 e7e5 ...").</summary>
    public static Game Replay(string startFen, string uciMoves)
    {
        var game = new Game(startFen, recordSan: true);
        foreach (var uci in uciMoves.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (game.IsOver) break;
            int from = Square.Parse(uci.AsSpan(0, 2)), to = Square.Parse(uci.AsSpan(2, 2));
            var promo = uci.Length > 4 ? PieceExtensions.PieceTypeFromLetter(uci[4]) : PieceType.None;
            if (!game.Position.TryFindLegalMove(from, to, promo, out var m))
                throw new InvalidOperationException($"Lichess sent a move we think is illegal: {uci}");
            game.Play(m);
        }
        return game;
    }

    private void Finish(string gameId, JsonElement state, string status, Color? us, string white, string black, Game game)
    {
        string? winner = state.TryGetProperty("winner", out var w) ? w.GetString() : null;
        string outcome;
        if (winner is null) { Interlocked.Increment(ref _draws); outcome = "draw"; }
        else if (us is { } c && winner == (c == Color.White ? "white" : "black")) { Interlocked.Increment(ref _wins); outcome = "won"; }
        else { Interlocked.Increment(ref _losses); outcome = "lost"; }
        Console.WriteLine($"Game {gameId} over: {outcome} ({status}) after {game.Moves.Count} moves. {Summary}");
        if (PgnPath is null) return;
        try
        {
            lock (this) File.AppendAllText(PgnPath, game.ToPgn(white, black, eventName: $"lichess https://lichess.org/{gameId}") + "\n");
        }
        catch (IOException) { }
    }

    /// <summary>Every few minutes when idle, challenge a random online bot (casual games).</summary>
    public async Task ChallengeBotsLoopAsync(string clock, CancellationToken ct)
    {
        var parts = clock.Split('+');
        int limit = (int)(double.Parse(parts[0])), increment = parts.Length > 1 ? int.Parse(parts[1]) : 0;
        var rng = new Random();
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            if (StopAccepting || _games.Count >= MaxGames) continue;
            var online = new List<string>();
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(20));
                await foreach (var b in api.StreamAsync("api/bot/online?nb=50", cts.Token))
                    if (b.TryGetProperty("username", out var u) && u.GetString() is { } name && !string.Equals(name, username, StringComparison.OrdinalIgnoreCase))
                        online.Add(name);
            }
            catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException) { }
            if (online.Count == 0) continue;
            string target = online[rng.Next(online.Count)];
            Console.WriteLine($"Challenging {target} ({limit / 60.0:0.#}+{increment}, casual).");
            await api.PostAsync($"api/challenge/{target}", new()
            {
                ["rated"] = "false", ["clock.limit"] = limit.ToString(), ["clock.increment"] = increment.ToString(), ["variant"] = "standard",
            });
            await Task.Delay(TimeSpan.FromMinutes(2), ct); // give them time to answer before trying someone else
        }
    }
}
