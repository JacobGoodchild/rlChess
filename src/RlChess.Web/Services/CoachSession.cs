using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.JSInterop;
using RlChess.Engine;
using RlChess.Engine.Coach;

namespace RlChess.Web.Services;

/// <summary>
/// The Coach: your chess.com games, Stockfish's analysis of them, and your mistake puzzles. Everything
/// is kept in this browser (IndexedDB, see wwwroot/js/coachdb.js). One instance for the whole visit; the
/// background analysis runs while the Coach page is open.
/// </summary>
public sealed class CoachSession(IJSRuntime js, HttpClient http, Openings openings, Analysis analysis) : IAsyncDisposable
{
    /// <summary>Bump when the stored data's layout changes; older data is then cleared (the games are fetched again).</summary>
    public const int FormatVersion = 1;
    public const int DefaultMaxGames = 200;
    /// <summary>Stockfish workers analysing at once: one per CPU core, leaving one for the page (1 to 8).</summary>
    public int Workers { get; private set; } = 2;

    private IJSObjectReference? _db;
    private Task? _loading;
    private readonly Dictionary<string, CoachGameInfo> _games = new();
    private readonly Dictionary<string, GameAnalysis> _analysis = new();
    private readonly Dictionary<string, AnalysedGame> _built = new();
    private readonly Dictionary<string, ReviewCard> _cards = new();
    private HashSet<string> _seen = new();
    private readonly Dictionary<int, CoachReport> _reports = new(); // by time class (-1 = all; a null key isn't allowed)
    private readonly List<StockfishEngine> _engines = new();
    private CancellationTokenSource? _runCts;
    private readonly HashSet<string> _inProgress = new();

    /// <summary>Goes up whenever something visible changes (the page polls it).</summary>
    public int Version { get; private set; }
    public string Username { get; private set; } = "";
    public int MaxGames { get; private set; } = DefaultMaxGames;
    public DateTime? LastSync { get; private set; }
    public bool Syncing { get; private set; }
    public string? SyncMessage { get; private set; }
    public string? SyncError { get; private set; }
    /// <summary>New games found by the last sync.</summary>
    public int NewGames { get; private set; }
    public bool Running => _runCts is { IsCancellationRequested: false };
    public bool PausedByUser { get; set; }
    public string? EngineError { get; private set; }
    /// <summary>Positions analysed and the time it took, this visit (for the "about N s a game" estimate).</summary>
    public int PositionsDone { get; private set; }
    public TimeSpan AnalysisTime { get; private set; }
    public int GamesDoneThisVisit { get; private set; }
    private DateTime? _runStarted;
    private int _doneAtStart;

    /// <summary>Time left for the games still to analyse, from the speed so far in this run (null until measurable).</summary>
    public TimeSpan? EstimateLeft()
    {
        if (_runStarted is not { } t0 || !Running) return null;
        int done = GamesDoneThisVisit - _doneAtStart;
        if (done < 2) return null;
        double perGame = (DateTime.UtcNow - t0).TotalSeconds / done;
        return TimeSpan.FromSeconds(perGame * Pending);
    }

    /// <summary>The newest games (up to <see cref="MaxGames"/>), newest first.</summary>
    public List<CoachGameInfo> Games => _games.Values.Where(g => g.TimeClass != TimeClass.Daily)
        .OrderByDescending(g => g.EndUtc).Take(MaxGames).ToList();

    public int AnalysedCount => Games.Count(g => _built.ContainsKey(g.Id));
    public bool IsAnalysed(string id) => _built.ContainsKey(id);
    public AnalysedGame? Get(string id) => _built.GetValueOrDefault(id);
    public IEnumerable<AnalysedGame> Analysed => Games.Select(g => _built.GetValueOrDefault(g.Id)).OfType<AnalysedGame>();

    private async Task<IJSObjectReference> Db() => _db ??= await js.InvokeAsync<IJSObjectReference>("import", "./js/coachdb.js?v=1");

    public Task LoadAsync() => _loading ??= Load();

    private async Task Load()
    {
        var db = await Db();
        var format = await db.InvokeAsync<string?>("get", "meta", "format");
        if (format is not null && format != FormatVersion.ToString())
        {
            Console.WriteLine($"[rlChess] Coach data is from an older version ({format}); clearing it.");
            await db.InvokeVoidAsync("clearAll");
        }
        await db.InvokeVoidAsync("put", "meta", "format", FormatVersion.ToString());
        Username = await db.InvokeAsync<string?>("get", "meta", "username") ?? "";
        if (int.TryParse(await db.InvokeAsync<string?>("get", "meta", "maxGames"), out var max)) MaxGames = max;
        if (DateTime.TryParse(await db.InvokeAsync<string?>("get", "meta", "lastSync"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var ls)) LastSync = ls;
        _seen = ((await db.InvokeAsync<string?>("get", "meta", "seen")) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet();

        var games = await All("games");
        for (int i = 0; i < games.Keys.Length; i++)
        {
            try { var g = CoachGameInfo.FromJson(games.Values[i]); _games[g.Id] = g; }
            catch (Exception e) { Console.WriteLine($"[rlChess] Skipped a stored game: {e.Message}"); }
        }
        var cards = await All("cards");
        foreach (var v in cards.Values) if (ReviewCard.Decode(v) is { } c) _cards[c.Id] = c;

        var stored = await All("analysis");
        var book = await openings.LoadAsync();
        for (int i = 0; i < stored.Keys.Length; i++)
        {
            if (!_games.TryGetValue(stored.Keys[i], out var info)) continue;
            try
            {
                var pgn = Pgn.Parse(info.Pgn);
                if (GameAnalysis.Decode(stored.Values[i], pgn.Game) is not { } a) continue;
                _analysis[info.Id] = a;
                if (a.Done) Add(info, pgn, a, book);
            }
            catch (FormatException e) { Console.WriteLine($"[rlChess] Skipped stored analysis: {e.Message}"); }
            if (i % 10 == 9) await Task.Yield();
        }
        Changed();
    }

    /// <summary>A store's keys and values (the JS side sends them as one flat array).</summary>
    private sealed record KeysValues(string[] Keys, string[] Values);

    private async Task<KeysValues> All(string store)
    {
        var flat = await (await Db()).InvokeAsync<string[]>("all", store);
        int n = flat.Length / 2;
        var keys = new string[n];
        var values = new string[n];
        for (int i = 0; i < n; i++) { keys[i] = flat[2 * i]; values[i] = flat[2 * i + 1]; }
        return new KeysValues(keys, values);
    }

    private void Add(CoachGameInfo info, PgnGame pgn, GameAnalysis a, OpeningBook? book)
    {
        var built = AnalysedGame.Build(info, pgn, a, book);
        _built[info.Id] = built;
        var today = DateOnly.FromDateTime(DateTime.Now);
        foreach (var f in built.Findings)
            if (f.Puzzle is { } p && !_cards.ContainsKey(p.Id))
            {
                _cards[p.Id] = ReviewCard.New(p.Id, today);
                _ = SaveCard(_cards[p.Id]);
            }
    }

    private void Changed()
    {
        _reports.Clear();
        Version++;
    }

    public CoachReport Report(TimeClass? only)
    {
        int key = only is TimeClass c ? (int)c : -1;
        if (!_reports.TryGetValue(key, out var r)) _reports[key] = r = CoachReport.Build(Analysed, only);
        return r;
    }

    // ================================================================== settings

    public async Task SetUsername(string name)
    {
        name = name.Trim();
        if (string.Equals(name, Username, StringComparison.OrdinalIgnoreCase) && name.Length > 0) return;
        if (Username.Length > 0 && !string.Equals(name, Username, StringComparison.OrdinalIgnoreCase))
            await ClearData(keepUsername: false); // another player's games don't mix with these
        Username = name;
        await (await Db()).InvokeVoidAsync("put", "meta", "username", name);
        Changed();
    }

    public async Task SetMaxGames(int max)
    {
        MaxGames = Math.Clamp(max, 20, 2000);
        await (await Db()).InvokeVoidAsync("put", "meta", "maxGames", MaxGames.ToString());
        Changed();
    }

    // ================================================================== fetching games

    /// <summary>
    /// Fetches new games from chess.com: newest month first, stopping at games already stored (or once
    /// there are enough on the first sync). Gentle with the API: one request at a time with a short pause.
    /// </summary>
    public async Task SyncAsync()
    {
        if (Syncing || Username.Length == 0) return;
        Syncing = true;
        SyncError = null;
        NewGames = 0;
        SyncMessage = "Asking chess.com for your games…";
        Changed();
        try
        {
            var user = Uri.EscapeDataString(Username.ToLowerInvariant());
            var archives = ChessCom.ParseArchives(await Fetch($"https://api.chess.com/pub/player/{user}/games/archives"));
            DateTime newestStored = _games.Count == 0 ? DateTime.MinValue : _games.Values.Max(g => g.EndUtc);
            var added = new List<CoachGameInfo>();
            int months = 0;
            foreach (var url in archives)
            {
                months++;
                SyncMessage = $"Fetching {MonthName(url)}…";
                Version++;
                var month = ChessCom.ParseMonth(await Fetch(url), Username);
                var fresh = month.Where(g => !_games.ContainsKey(g.Id)).ToList();
                added.AddRange(fresh);
                foreach (var g in fresh) _games[g.Id] = g;
                if (fresh.Count > 0)
                    await (await Db()).InvokeVoidAsync("putMany", "games", fresh.Select(g => g.Id).ToArray(), fresh.Select(g => g.ToJson()).ToArray());
                // Reached games we already had, or have enough: stop.
                if (month.Any(g => g.EndUtc <= newestStored)) break;
                if (_games.Values.Count(g => g.TimeClass != TimeClass.Daily) >= MaxGames) break;
                await Task.Delay(400);
            }
            NewGames = added.Count(g => g.TimeClass != TimeClass.Daily);
            LastSync = DateTime.UtcNow;
            await (await Db()).InvokeVoidAsync("put", "meta", "lastSync", LastSync.Value.ToString("o"));
            SyncMessage = NewGames == 0 ? "Up to date: no new games." : $"{NewGames} new game{(NewGames == 1 ? "" : "s")}.";
            if (archives.Count == 0) SyncMessage = "chess.com has no games for this account yet.";
        }
        catch (SyncException e)
        {
            SyncError = e.Message;
            SyncMessage = null;
        }
        catch (Exception e)
        {
            Console.WriteLine($"[rlChess] Sync failed: {e}");
            SyncError = "Couldn't reach chess.com (you may be offline). You can still upload a PGN file of your games.";
            SyncMessage = null;
        }
        finally
        {
            Syncing = false;
            Changed();
        }
    }

    private sealed class SyncException(string message) : Exception(message);

    private async Task<string> Fetch(string url)
    {
        using var response = await http.GetAsync(url);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new SyncException($"chess.com doesn't know the username \"{Username}\". Check the spelling.");
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
            throw new SyncException("chess.com asked us to slow down. Try again in a few minutes, or upload a PGN file of your games instead.");
        if (!response.IsSuccessStatusCode)
            throw new SyncException($"chess.com answered with an error ({(int)response.StatusCode}). Try again later, or upload a PGN file.");
        return await response.Content.ReadAsStringAsync();
    }

    private static string MonthName(string archiveUrl)
    {
        var parts = archiveUrl.TrimEnd('/').Split('/');
        return parts.Length >= 2 && int.TryParse(parts[^2], out var y) && int.TryParse(parts[^1], out var m)
            ? new DateTime(y, m, 1).ToString("MMMM yyyy") : "a month";
    }

    /// <summary>Adds games from an exported PGN file (the fallback when the API can't be used). Returns how many were new.</summary>
    public async Task<int> ImportPgn(string text)
    {
        var games = ChessCom.FromPgnFile(text, Username).Where(g => !_games.ContainsKey(g.Id)).ToList();
        foreach (var g in games) _games[g.Id] = g;
        if (games.Count > 0)
            await (await Db()).InvokeVoidAsync("putMany", "games", games.Select(g => g.Id).ToArray(), games.Select(g => g.ToJson()).ToArray());
        NewGames = games.Count;
        SyncMessage = $"{games.Count} game{(games.Count == 1 ? "" : "s")} added from the file.";
        SyncError = null;
        Changed();
        return games.Count;
    }

    /// <summary>Lets the page read a picked file through the same module.</summary>
    public async Task<string?> ReadFile(Microsoft.AspNetCore.Components.ElementReference input) =>
        await (await Db()).InvokeAsync<string?>("readFile", input);

    // ================================================================== analysis

    /// <summary>Games still to analyse, newest first.</summary>
    public int Pending => Games.Count(g => !_built.ContainsKey(g.Id));

    /// <summary>Starts (or resumes) the background analysis. Newest games first; two at a time.</summary>
    public void Start()
    {
        if (Running || PausedByUser || analysis.Error is not null) return;
        if (Pending == 0) return;
        var cts = _runCts = new CancellationTokenSource();
        _runStarted = DateTime.UtcNow;
        _doneAtStart = GamesDoneThisVisit;
        _ = StartWorkers(cts.Token);
        Changed();
    }

    private async Task StartWorkers(CancellationToken ct)
    {
        try { Workers = Math.Clamp(await (await Db()).InvokeAsync<int>("cores") - 1, 1, 8); }
        catch (Exception) { Workers = 2; }
        Console.WriteLine($"[rlChess] Coach: analysing with {Workers} Stockfish workers.");
        for (int i = 0; i < Workers; i++) _ = Work(i, ct);
        Changed();
    }

    public void Pause()
    {
        _runCts?.Cancel();
        _runCts = null;
        Changed();
    }

    private async Task Work(int index, CancellationToken ct)
    {
        while (_engines.Count <= index) _engines.Add(new StockfishEngine(js));
        var engine = new TimedEngine(_engines[index], this);
        var book = await openings.LoadAsync();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var next = Games.FirstOrDefault(g => !_built.ContainsKey(g.Id) && !_inProgress.Contains(g.Id));
                if (next is null) break;
                _inProgress.Add(next.Id);
                try
                {
                    PgnGame pgn;
                    try { pgn = Pgn.Parse(next.Pgn); }
                    catch (FormatException e)
                    {
                        Console.WriteLine($"[rlChess] Couldn't read game {next.Id}: {e.Message}");
                        _games.Remove(next.Id);
                        continue;
                    }
                    var sw = Stopwatch.StartNew();
                    var a = await CoachAnalyser.Run(pgn.Game, next.Me, _analysis.GetValueOrDefault(next.Id), engine, CoachBudget.Default,
                        async partial => { _analysis[next.Id] = partial; await SaveAnalysis(next.Id, partial); }, ct, book.BookPlies(pgn.Game));
                    Console.WriteLine($"[rlChess] Coach: game {next.Id} ({pgn.Game.Moves.Count} plies) in {sw.ElapsedMilliseconds} ms (worker {index}).");
                    _analysis[next.Id] = a;
                    Add(next, pgn, a, book);
                    GamesDoneThisVisit++;
                    Changed();
                }
                finally { _inProgress.Remove(next.Id); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            EngineError = e.Message;
            Console.WriteLine($"[rlChess] Coach analysis stopped: {e}");
            _runCts?.Cancel();
        }
        finally
        {
            if (_inProgress.Count == 0 && _runCts is { } c && (Pending == 0 || c.IsCancellationRequested)) _runCts = null;
            Changed();
        }
    }

    private async Task SaveAnalysis(string id, GameAnalysis a)
    {
        try { await (await Db()).InvokeVoidAsync("put", "analysis", id, a.Encode()); }
        catch (Exception e) { Console.WriteLine($"[rlChess] Couldn't save analysis: {e.Message}"); }
    }

    /// <summary>Times each analysis (to estimate how long the rest will take).</summary>
    private sealed class TimedEngine(IAnalysisEngine inner, CoachSession owner) : IAnalysisEngine
    {
        public string Name => inner.Name;
        public async Task<PositionEval> AnalyseAsync(Position position, AnalysisLimit limit, Action<PositionEval>? progress, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var r = await inner.AnalyseAsync(position, limit, progress, ct);
            owner.PositionsDone++;
            owner.AnalysisTime += sw.Elapsed;
            if (owner.PositionsDone % 10 == 0) owner.Version++;
            return r;
        }
    }

    /// <summary>The review the Play page shows (eval bar, badges), made from the Coach's analysis so nothing is analysed twice.</summary>
    public void ShareReview(AnalysedGame g)
    {
        var evals = new List<PositionEval>();
        for (int ply = 0; ply <= g.Game.Moves.Count; ply++) evals.Add(g.Analysis.At(ply) ?? new PositionEval(EvalScore.FromCentipawns(0), null));
        var whiteWin = new List<double>();
        var p = Position.FromFen(g.Game.StartFen);
        for (int ply = 0; ply <= g.Game.Moves.Count; ply++)
        {
            double w = evals[ply].Score.WinPercent;
            whiteWin.Add(p.SideToMove == Color.White ? w : 100 - w);
            if (ply < g.Game.Moves.Count) p.MakeMove(g.Game.Moves[ply]);
        }
        analysis.Reviews[Analysis.GameKey(g.Game)] = new GameReviewResult
        {
            Engine = "Stockfish", Evals = evals, Moves = g.Moves, WhiteWin = whiteWin,
            WhiteAccuracy = MoveReview.GameAccuracy(whiteWin, g.Moves, Color.White),
            BlackAccuracy = MoveReview.GameAccuracy(whiteWin, g.Moves, Color.Black),
        };
    }

    // ================================================================== daily task and puzzles

    public bool Seen(Finding f) => _seen.Contains(f.Id);

    public async Task MarkSeen(Finding f)
    {
        if (!_seen.Add(f.Id)) return;
        await (await Db()).InvokeVoidAsync("put", "meta", "seen", string.Join('\n', _seen));
        Version++;
    }

    /// <summary>Every mistake puzzle with its card, the finding it came from, and its game.</summary>
    public List<(Puzzle Puzzle, ReviewCard Card, Finding Finding, AnalysedGame Game)> PuzzleCards() =>
        Analysed.SelectMany(g => g.Findings.Where(f => f.Puzzle is not null).Select(f => (f.Puzzle!, _cards.GetValueOrDefault(f.Puzzle!.Id)!, f, g)))
            .Where(x => x.Item2 is not null).ToList();

    public List<(Puzzle Puzzle, ReviewCard Card, Finding Finding, AnalysedGame Game)> DuePuzzles()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        return PuzzleCards().Where(x => x.Card.IsDue(today)).OrderBy(x => x.Card.Due).ThenByDescending(x => x.Game.When).ToList();
    }

    public async Task RecordPuzzle(string puzzleId, bool correct)
    {
        if (!_cards.TryGetValue(puzzleId, out var c)) return;
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (!c.IsDue(today)) return; // extra practice doesn't move the schedule
        _cards[puzzleId] = c.After(correct, today);
        await SaveCard(_cards[puzzleId]);
        Version++;
    }

    private async Task SaveCard(ReviewCard c)
    {
        try { await (await Db()).InvokeVoidAsync("put", "cards", c.Id, c.Encode()); }
        catch (Exception e) { Console.WriteLine($"[rlChess] Couldn't save a puzzle card: {e.Message}"); }
    }

    // ================================================================== clear, export, import

    public async Task ClearData(bool keepUsername = true)
    {
        Pause();
        var db = await Db();
        await db.InvokeVoidAsync("clearAll");
        await db.InvokeVoidAsync("put", "meta", "format", FormatVersion.ToString());
        _games.Clear(); _analysis.Clear(); _built.Clear(); _cards.Clear(); _seen.Clear();
        LastSync = null;
        SyncMessage = SyncError = null;
        if (keepUsername && Username.Length > 0) await db.InvokeVoidAsync("put", "meta", "username", Username);
        else Username = "";
        Changed();
    }

    /// <summary>All the Coach's data as one JSON text (to move it to another computer).</summary>
    public async Task<string> Export()
    {
        var db = await Db();
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("app", "rlChess coach");
            w.WriteNumber("format", FormatVersion);
            foreach (var store in new[] { "games", "analysis", "meta", "cards" })
            {
                var kv = await All(store);
                w.WriteStartObject(store);
                for (int i = 0; i < kv.Keys.Length; i++) w.WriteString(kv.Keys[i], kv.Values[i]);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Reads an <see cref="Export"/> file, replacing what's here. Returns an error message, or null.</summary>
    public async Task<string?> Import(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("app", out var app) || app.GetString() != "rlChess coach") return "That file isn't a Coach backup.";
            if (root.GetProperty("format").GetInt32() != FormatVersion) return "That backup is from a different version of the Coach.";
            Pause();
            var db = await Db();
            await db.InvokeVoidAsync("clearAll");
            foreach (var store in new[] { "games", "analysis", "meta", "cards" })
            {
                if (!root.TryGetProperty(store, out var obj)) continue;
                var props = obj.EnumerateObject().ToList();
                await db.InvokeVoidAsync("putMany", store, props.Select(p => p.Name).ToArray(), props.Select(p => p.Value.GetString() ?? "").ToArray());
            }
            _games.Clear(); _analysis.Clear(); _built.Clear(); _cards.Clear(); _seen.Clear();
            _loading = null;
            await LoadAsync();
            return null;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return "That file couldn't be read.";
        }
    }

    public async ValueTask DisposeAsync()
    {
        _runCts?.Cancel();
        foreach (var e in _engines) await e.DisposeAsync();
        if (_db is not null) { try { await _db.DisposeAsync(); } catch (JSDisconnectedException) { } }
    }
}
