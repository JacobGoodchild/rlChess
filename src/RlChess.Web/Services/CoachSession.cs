using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.JSInterop;
using RlChess.Engine.Lessons;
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
    /// <summary>Profiles: each chess.com username with its own database. Goes up on every switch, so late results from the old one are dropped.</summary>
    private List<Profile> _profiles = new();
    private int _generation;
    public sealed record Profile(string User, string Db);
    public IReadOnlyList<string> Profiles => _profiles.Select(p => p.User).ToList();
    public const string FirstDb = "rlchess-coach";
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
    /// <summary>The last day today's practice was finished, and the run of days in a row up to it.</summary>
    public DateOnly? LastPracticeDay { get; private set; }
    public int PracticeStreak { get; private set; }
    public bool DoneToday => LastPracticeDay == DateOnly.FromDateTime(DateTime.Now);
    /// <summary>Days in a row, if the run is still alive (practised today or yesterday).</summary>
    public int CurrentStreak => LastPracticeDay is { } d && d >= DateOnly.FromDateTime(DateTime.Now).AddDays(-1) ? PracticeStreak : 0;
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
    public List<CoachGameInfo> Games
    {
        get
        {
            // Cached: the page asks many times per refresh. Rebuilt when the set of games (or the limit) changes.
            if (_gamesCache is null || _gamesCacheCount != _games.Count || _gamesCacheMax != MaxGames)
            {
                _gamesCache = _games.Values.Where(g => g.TimeClass != TimeClass.Daily).OrderByDescending(g => g.EndUtc).Take(MaxGames).ToList();
                _gamesCacheCount = _games.Count;
                _gamesCacheMax = MaxGames;
            }
            return _gamesCache;
        }
    }
    private List<CoachGameInfo>? _gamesCache;
    private int _gamesCacheCount = -1, _gamesCacheMax;

    public int AnalysedCount => Games.Count(g => _built.ContainsKey(g.Id) || _toBuild.Contains(g.Id));
    public bool IsAnalysed(string id) => _built.ContainsKey(id);
    public AnalysedGame? Get(string id) => _built.GetValueOrDefault(id);
    public IEnumerable<AnalysedGame> Analysed => Games.Select(g => _built.GetValueOrDefault(g.Id)).OfType<AnalysedGame>();

    private async Task<IJSObjectReference> Db() => _db ??= await js.InvokeAsync<IJSObjectReference>("import", "./js/coachdb.js?v=1");

    public Task LoadAsync() => _loading ??= Load();

    private async Task Load()
    {
        var db = await Db();
        if (_profiles.Count == 0) await LoadProfiles(db);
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
        LastPracticeDay = DateOnly.TryParse(await db.InvokeAsync<string?>("get", "meta", "lastDay"), System.Globalization.CultureInfo.InvariantCulture, out var lpd) ? lpd : null;
        PracticeStreak = int.TryParse(await db.InvokeAsync<string?>("get", "meta", "dayStreak"), out var ps) ? ps : 0;
        _seen = ((await db.InvokeAsync<string?>("get", "meta", "seen")) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        _lessons = LessonProgress.Parse(await db.InvokeAsync<string?>("get", "meta", "lessons"));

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
        // Newest first; the first few are built before the page shows, the rest just after (in the background),
        // so a big history opens quickly. Building is what costs time (replaying every move through the rules).
        var order = Enumerable.Range(0, stored.Keys.Length)
            .Where(i => _games.ContainsKey(stored.Keys[i]))
            .OrderByDescending(i => _games[stored.Keys[i]].EndUtc).ToList();
        var later = new List<(CoachGameInfo Info, string Stored)>();
        foreach (int i in order)
        {
            var info = _games[stored.Keys[i]];
            if (!stored.Values[i].StartsWith($"v{GameAnalysis.CurrentVersion}|1|")) { LoadOne(info, stored.Values[i], book); continue; } // unfinished: keep for resuming
            if (_built.Count < FirstBuild) LoadOne(info, stored.Values[i], book);
            else { later.Add((info, stored.Values[i])); _toBuild.Add(info.Id); }
            if (_built.Count % 10 == 9) await Task.Yield();
        }
        Changed();
        if (later.Count > 0) _ = BuildLater(later, book, _generation);
    }

    /// <summary>Games built before the Coach shows (the rest follow in the background).</summary>
    private const int FirstBuild = 12;
    /// <summary>Stored, finished analyses not built yet (they count as analysed; the workers skip them).</summary>
    private readonly HashSet<string> _toBuild = new();
    public bool Building => _toBuild.Count > 0;

    private void LoadOne(CoachGameInfo info, string stored, OpeningBook? book)
    {
        try
        {
            var pgn = Pgn.Parse(info.Pgn);
            if (GameAnalysis.Decode(stored, pgn.Game) is not { } a) return;
            _analysis[info.Id] = a;
            if (a.Done) Add(info, pgn, a, book);
        }
        catch (FormatException e) { Console.WriteLine($"[rlChess] Skipped stored analysis: {e.Message}"); }
    }

    private async Task BuildLater(List<(CoachGameInfo Info, string Stored)> later, OpeningBook? book, int gen)
    {
        var sw = Stopwatch.StartNew();
        int n = 0;
        foreach (var (info, stored) in later)
        {
            if (gen != _generation) return;
            if (n % 4 == 0) await Task.Yield(); // a breather for the page every few games (each one costs a few ms)
            LoadOne(info, stored, book);
            _toBuild.Remove(info.Id);
            if (++n % 50 == 0) Changed();
        }
        Changed();
        Console.WriteLine($"[rlChess] Coach: built {n} more stored games in {sw.ElapsedMilliseconds} ms.");
    }

    private async Task LoadProfiles(IJSObjectReference db)
    {
        string? json = await db.InvokeAsync<string?>("loadProfiles");
        string active = "";
        if (json is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                active = doc.RootElement.GetProperty("active").GetString() ?? "";
                foreach (var p in doc.RootElement.GetProperty("list").EnumerateArray())
                    _profiles.Add(new Profile(p.GetProperty("user").GetString()!, p.GetProperty("db").GetString()!));
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { _profiles.Clear(); }
        }
        else
        {
            // Before profiles: the one database holds one username's games.
            await db.InvokeVoidAsync("use", FirstDb);
            var user = await db.InvokeAsync<string?>("get", "meta", "username");
            if (!string.IsNullOrWhiteSpace(user)) { _profiles.Add(new Profile(user, FirstDb)); active = user; }
        }
        var current = _profiles.FirstOrDefault(p => p.User.Equals(active, StringComparison.OrdinalIgnoreCase)) ?? _profiles.FirstOrDefault();
        await db.InvokeVoidAsync("use", current?.Db ?? FirstDb);
        await SaveProfiles(current?.User ?? "");
    }

    private async Task SaveProfiles(string active)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("active", active);
            w.WriteStartArray("list");
            foreach (var p in _profiles) { w.WriteStartObject(); w.WriteString("user", p.User); w.WriteString("db", p.Db); w.WriteEndObject(); }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        await (await Db()).InvokeVoidAsync("saveProfiles", System.Text.Encoding.UTF8.GetString(ms.ToArray()));
    }

    /// <summary>Opens a username's profile, making it if it's new. Other profiles' data is kept.</summary>
    public async Task SwitchTo(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return;
        await LoadAsync();
        var p = _profiles.FirstOrDefault(x => x.User.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (p is null)
        {
            // The first database is used by the first profile; later ones get their own.
            string dbName = _profiles.Count == 0 && !_profiles.Any(x => x.Db == FirstDb) ? FirstDb : $"{FirstDb}-{SafeName(name)}";
            while (_profiles.Any(x => x.Db == dbName)) dbName += "-x";
            p = new Profile(name, dbName);
            _profiles.Add(p);
        }
        Pause();
        _generation++;
        _games.Clear(); _analysis.Clear(); _built.Clear(); _cards.Clear(); _seen.Clear(); _lessons.Clear(); _inProgress.Clear(); _toBuild.Clear();
        LastSync = null; SyncMessage = SyncError = null; NewGames = 0; MaxGames = DefaultMaxGames;
        LastPracticeDay = null; PracticeStreak = 0;
        PausedByUser = false; // a pause was for the other player
        _others.Clear();
        var db = await Db();
        await db.InvokeVoidAsync("use", p.Db);
        await SaveProfiles(p.User);
        _loading = Load();
        await _loading;
        if (Username.Length == 0)
        {
            Username = p.User;
            await db.InvokeVoidAsync("put", "meta", "username", p.User);
        }
        Changed();
    }

    /// <summary>Deletes a profile and everything kept for it; opens another one (or none).</summary>
    public async Task RemoveProfile(string name)
    {
        var p = _profiles.FirstOrDefault(x => x.User.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (p is null) return;
        bool wasActive = p.User.Equals(Username, StringComparison.OrdinalIgnoreCase);
        if (wasActive) { Pause(); _generation++; }
        _profiles.Remove(p);
        await (await Db()).InvokeVoidAsync("drop", p.Db);
        if (!wasActive) { await SaveProfiles(Username); Changed(); return; }
        if (_profiles.Count > 0) { await SwitchTo(_profiles[0].User); return; }
        _games.Clear(); _analysis.Clear(); _built.Clear(); _cards.Clear(); _seen.Clear(); _toBuild.Clear(); _generation++;
        Username = ""; LastSync = null; SyncMessage = SyncError = null;
        await (await Db()).InvokeVoidAsync("use", FirstDb);
        await SaveProfiles("");
        Changed();
    }

    private readonly Dictionary<string, List<AnalysedGame>> _others = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Another profile's analysed games (read from its database, not switched to), for comparing. Cached for the visit.</summary>
    public async Task<List<AnalysedGame>> GamesOf(string user)
    {
        if (user.Equals(Username, StringComparison.OrdinalIgnoreCase)) return Analysed.ToList();
        if (_others.TryGetValue(user, out var cached)) return cached;
        var p = _profiles.FirstOrDefault(x => x.User.Equals(user, StringComparison.OrdinalIgnoreCase));
        var list = new List<AnalysedGame>();
        if (p is null) return list;
        var db = await Db();
        var games = await db.InvokeAsync<string[]>("allFrom", p.Db, "games");
        var analyses = await db.InvokeAsync<string[]>("allFrom", p.Db, "analysis");
        var infos = new Dictionary<string, CoachGameInfo>();
        for (int i = 0; i + 1 < games.Length; i += 2)
            try { var g = CoachGameInfo.FromJson(games[i + 1]); infos[g.Id] = g; } catch (Exception) { }
        var book = await openings.LoadAsync();
        for (int i = 0; i + 1 < analyses.Length; i += 2)
        {
            if (!infos.TryGetValue(analyses[i], out var info) || info.TimeClass == TimeClass.Daily) continue;
            try
            {
                var pgn = Pgn.Parse(info.Pgn);
                if (GameAnalysis.Decode(analyses[i + 1], pgn.Game) is { Done: true } a) list.Add(AnalysedGame.Build(info, pgn, a, book));
            }
            catch (FormatException) { }
            if (i % 20 == 18) await Task.Yield();
        }
        list = list.OrderByDescending(g => g.When).Take(MaxGames).ToList();
        _others[user] = list;
        return list;
    }

    private static string SafeName(string s) => new(s.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());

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
        _gamesCache = null;
        Version++;
    }

    public CoachReport Report(TimeClass? only)
    {
        int key = only is TimeClass c ? (int)c : -1;
        if (!_reports.TryGetValue(key, out var r)) _reports[key] = r = CoachReport.Build(Analysed, only);
        return r;
    }

    // ================================================================== settings

    /// <summary>Opens (or makes) this username's profile.</summary>
    public Task SetUsername(string name) => SwitchTo(name);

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
            SyncError = "Something went wrong while fetching your games. Try again, or upload a PGN file of your games.";
            SyncMessage = null;
        }
        finally
        {
            Syncing = false;
            Changed();
        }
    }

    private sealed class SyncException(string message) : Exception(message);

    /// <summary>Waits between retries when chess.com is busy or the connection fails: growing gaps, then give up.</summary>
    public static readonly TimeSpan[] RetryGaps = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private async Task<string> Fetch(string url)
    {
        for (int attempt = 0; ; attempt++)
        {
            string? problem;
            try
            {
                using var response = await http.GetAsync(url);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new SyncException($"chess.com doesn't know the username \"{Username}\". Check the spelling.");
                if (response.IsSuccessStatusCode) return await response.Content.ReadAsStringAsync();
                problem = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden
                    ? "chess.com asked us to slow down"
                    : $"chess.com answered with an error ({(int)response.StatusCode})";
            }
            catch (HttpRequestException e)
            {
                Console.WriteLine($"[rlChess] chess.com request failed: {e.Message}");
                problem = "Couldn't reach chess.com";
            }
            if (attempt >= RetryGaps.Length)
                throw new SyncException($"{problem}, even after waiting. Try again in a few minutes, or upload a PGN file of your games instead.");
            var gap = RetryGaps[attempt];
            SyncMessage = $"{problem}. Trying again in {gap.TotalSeconds:0} s…";
            Version++;
            await Task.Delay(gap);
        }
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

    /// <summary>Draws a summary picture and shares or downloads it. Returns "shared", "downloaded" or "cancelled".</summary>
    public async Task<string> ShareCard(string json) => await (await Db()).InvokeAsync<string>("shareCard", json);

    /// <summary>Lets the page read a picked file through the same module.</summary>
    public async Task<string?> ReadFile(Microsoft.AspNetCore.Components.ElementReference input) =>
        await (await Db()).InvokeAsync<string?>("readFile", input);

    // ================================================================== analysis

    /// <summary>Games still to analyse, newest first.</summary>
    public int Pending => Games.Count(g => !_built.ContainsKey(g.Id) && !_toBuild.Contains(g.Id));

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
        int gen = _generation;
        try
        {
            while (!ct.IsCancellationRequested && gen == _generation)
            {
                var next = Games.FirstOrDefault(g => !_built.ContainsKey(g.Id) && !_toBuild.Contains(g.Id) && !_inProgress.Contains(g.Id));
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
                        async partial => { if (gen != _generation) return; _analysis[next.Id] = partial; await SaveAnalysis(next.Id, partial); }, ct, book.BookPlies(pgn.Game));
                    if (gen != _generation) break; // switched to another profile meanwhile
                    Console.WriteLine($"[rlChess] Coach: game {next.Id} ({pgn.Game.Moves.Count} plies) in {sw.ElapsedMilliseconds} ms (worker {index}).");
                    _analysis[next.Id] = a;
                    Add(next, pgn, a, book);
                    GamesDoneThisVisit++;
                    Changed();
                }
                finally { if (gen == _generation) _inProgress.Remove(next.Id); }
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
            if (gen == _generation && _inProgress.Count == 0 && _runCts is { } c && (Pending == 0 || c.IsCancellationRequested)) _runCts = null;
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

    /// <summary>Today's practice: mistakes from his latest day of games he hasn't looked at, then due mistake puzzles.</summary>
    public sealed record TodayPlan(DateOnly? Day, List<Finding> Mistakes, List<(Puzzle Puzzle, ReviewCard Card, Finding Finding, AnalysedGame Game)> Puzzles)
    {
        public int Steps => Mistakes.Count + Puzzles.Count;
        /// <summary>About 45 s a mistake and 25 s a puzzle.</summary>
        public int Minutes => Steps == 0 ? 0 : Math.Max(1, (int)Math.Round(Mistakes.Count * 0.75 + Puzzles.Count * 0.4));
    }

    public const int TodayMistakes = 5, TodayPuzzles = 12;

    /// <summary>Marks today's practice done; returns the run of days in a row (today included).</summary>
    // ================================================================== lessons

    private Dictionary<string, LessonProgress> _lessons = new();

    /// <summary>Lesson progress for the current player (or this browser, when there's no Coach player).</summary>
    public LessonProgress LessonState(string id) => _lessons.GetValueOrDefault(id) ?? new LessonProgress();

    public async Task SaveLesson(string id, LessonProgress progress)
    {
        _lessons[id] = progress;
        await (await Db()).InvokeVoidAsync("put", "meta", "lessons", LessonProgress.Write(_lessons));
        Changed();
    }

    /// <summary>The player's rating (latest game, any time control), or null without games.</summary>
    public int? Rating => Games.OrderByDescending(g => g.EndUtc).Select(g => (int?)g.MyRating).FirstOrDefault(r => r > 0);

    public async Task<int> FinishDay()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        int streak = LastPracticeDay == today ? Math.Max(PracticeStreak, 1) : LastPracticeDay == today.AddDays(-1) ? PracticeStreak + 1 : 1;
        LastPracticeDay = today;
        PracticeStreak = streak;
        var db = await Db();
        await db.InvokeVoidAsync("put", "meta", "lastDay", today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        await db.InvokeVoidAsync("put", "meta", "dayStreak", streak.ToString());
        Version++;
        return streak;
    }

    public TodayPlan Today(TimeClass? only = null)
    {
        var games = Analysed.Where(g => only is null || g.Info.TimeClass == only).ToList();
        if (games.Count == 0) return new TodayPlan(null, [], []);
        var day = games.Max(g => DateOnly.FromDateTime(g.When.ToLocalTime()));
        var mistakes = games.Where(g => DateOnly.FromDateTime(g.When.ToLocalTime()) == day)
            .SelectMany(g => g.Findings).Where(f => f.Loss >= CoachThresholds.MistakeLoss && !Seen(f) && f.Best is not null)
            .OrderByDescending(f => f.Loss).Take(TodayMistakes).ToList();
        var ids = mistakes.Select(f => f.Id).ToHashSet();
        var puzzles = DuePuzzles().Where(x => !ids.Contains(x.Finding.Id) && (only is null || x.Game.Info.TimeClass == only)).Take(TodayPuzzles).ToList();
        return new TodayPlan(day, mistakes, puzzles);
    }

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
        _games.Clear(); _analysis.Clear(); _built.Clear(); _cards.Clear(); _seen.Clear(); _toBuild.Clear(); _generation++;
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
            // The backup's username gets (or replaces) its own profile.
            string? user = root.TryGetProperty("meta", out var meta) && meta.TryGetProperty("username", out var u) ? u.GetString() : null;
            if (!string.IsNullOrWhiteSpace(user) && !user.Equals(Username, StringComparison.OrdinalIgnoreCase)) await SwitchTo(user);
            Pause();
            _generation++;
            var db = await Db();
            await db.InvokeVoidAsync("clearAll");
            foreach (var store in new[] { "games", "analysis", "meta", "cards" })
            {
                if (!root.TryGetProperty(store, out var obj)) continue;
                var props = obj.EnumerateObject().ToList();
                await db.InvokeVoidAsync("putMany", store, props.Select(p => p.Name).ToArray(), props.Select(p => p.Value.GetString() ?? "").ToArray());
            }
            _games.Clear(); _analysis.Clear(); _built.Clear(); _cards.Clear(); _seen.Clear(); _toBuild.Clear(); _generation++;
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
