using Microsoft.JSInterop;
using RlChess.Engine;
using RlChess.Players;
using ChessGame = RlChess.Engine.Game;

namespace RlChess.Web.Services;

/// <summary>
/// The analysis engine for the evaluation bar and game review: Stockfish, or one of your own bots
/// (Settings → Advanced → Analysis by). Nothing is downloaded until it's first used.
/// </summary>
public sealed class Analysis(IJSRuntime js, Prefs prefs) : IAsyncDisposable
{
    private StockfishEngine? _stockfish;
    private (string Id, IAnalysisEngine Engine)? _bot;

    public IAnalysisEngine Engine
    {
        get
        {
            var source = prefs.AnalysisSource;
            if (source != "stockfish" && PlayerRegistry.Find(source) is { } entry && AnalysisBots.All.Contains(entry))
            {
                if (_bot?.Id != entry.Id) _bot = (entry.Id, new PlayerAnalysis(entry.CreatePlayer()));
                return _bot.Value.Engine;
            }
            return _stockfish ??= new StockfishEngine(js);
        }
    }

    public bool IsStockfish => Engine is StockfishEngine;

    /// <summary>Why the engine isn't working, if it isn't.</summary>
    public string? Error => _stockfish is { Error: { } e } && IsStockfish ? e : null;

    /// <summary>A sensible limit for one position: quick for the live bar, a bit deeper for review.</summary>
    public AnalysisLimit LimitFor(bool review) => IsStockfish
        ? (review ? new AnalysisLimit(Depth: 14, Time: TimeSpan.FromMilliseconds(1500), Lines: 2) : new AnalysisLimit(Depth: 20, Time: TimeSpan.FromSeconds(8)))
        : new AnalysisLimit(Time: prefs.ThinkLimit is { } t && t < TimeSpan.FromSeconds(2) ? t : TimeSpan.FromSeconds(1));

    /// <summary>Results of finished game reviews, by game (so coming back to a game keeps its review).</summary>
    public Dictionary<string, GameReviewResult> Reviews { get; } = new();

    public static string GameKey(ChessGame game) => game.StartFen + "|" + string.Join(" ", game.Moves.Select(m => m.ToUci()));

    public async ValueTask DisposeAsync()
    {
        if (_stockfish is not null) await _stockfish.DisposeAsync();
    }
}

/// <summary>Opening names, downloaded the first time they're needed (wwwroot/openings.tsv).</summary>
public sealed class Openings(HttpClient http)
{
    private Task<OpeningBook>? _loading;

    public OpeningBook? Book { get; private set; }

    public Task<OpeningBook> LoadAsync() => _loading ??= Load();

    private async Task<OpeningBook> Load()
    {
        try
        {
            Book = OpeningBook.Parse(await http.GetStringAsync("openings.tsv"));
        }
        catch (Exception e)
        {
            Console.WriteLine($"[rlChess] Opening names couldn't be loaded: {e.Message}");
            Book = OpeningBook.Parse("");
        }
        return Book;
    }
}

/// <summary>Bot ratings from the Arena's ratings command (wwwroot/ratings.json and ratings-history.json).</summary>
public sealed class BotRatings(HttpClient http)
{
    private Task<RatingsHistory>? _history;

    public Task<RatingsHistory> HistoryAsync() => _history ??= LoadHistory();

    private async Task<RatingsHistory> LoadHistory()
    {
        try { return RatingsHistory.Parse(await http.GetStringAsync("ratings-history.json")); }
        catch (Exception) { return new RatingsHistory(); }
    }

    private Task<List<VersionTest>>? _tests;

    /// <summary>Results of the automatic "did my change help?" tests (wwwroot/sprt-history.jsonl), newest first.</summary>
    public Task<List<VersionTest>> TestsAsync() => _tests ??= LoadTests();

    private async Task<List<VersionTest>> LoadTests()
    {
        var list = new List<VersionTest>();
        try
        {
            var text = await http.GetStringAsync("sprt-history.jsonl");
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    double? Num(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetDouble() : null;
                    list.Add(new VersionTest(r.GetProperty("date").GetString() ?? "", r.GetProperty("new").GetString() ?? "", r.GetProperty("old").GetString() ?? "",
                        r.GetProperty("result").GetString() ?? "", r.GetProperty("verdict").GetString() ?? "", r.GetProperty("games").GetInt32(), Num("elo"), Num("margin")));
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
        list.Reverse();
        return list;
    }

    private Task<RatingsFile>? _loading;

    public RatingsFile? File { get; private set; }

    public Task<RatingsFile> LoadAsync() => _loading ??= Load();

    private async Task<RatingsFile> Load()
    {
        try { File = RatingsFile.Parse(await http.GetStringAsync("ratings.json")); }
        catch (Exception) { File = new RatingsFile(); }
        return File;
    }
}

/// <summary>The puzzle set (wwwroot/puzzles.tsv, from the lichess puzzle database), loaded once when first needed.</summary>
public sealed class PuzzleBank(HttpClient http)
{
    private Task<List<Puzzle>>? _loading;

    public Task<List<Puzzle>> LoadAsync() => _loading ??= Load();

    private async Task<List<Puzzle>> Load()
    {
        try { return Puzzle.ParseAll(await http.GetStringAsync("puzzles.tsv")); }
        catch (Exception) { _loading = null; return []; }
    }

    private readonly Dictionary<string, Task<List<Puzzle>>> _themes = new();

    /// <summary>
    /// Puzzles with one theme: wwwroot/puzzles/&lt;theme&gt;.tsv if tools/make-puzzles.py made one (a bigger set,
    /// downloaded only when a lesson needs it), else the ones in the main set.
    /// </summary>
    public Task<List<Puzzle>> ThemeAsync(string theme)
    {
        if (!_themes.TryGetValue(theme, out var t)) _themes[theme] = t = LoadTheme(theme);
        return t;
    }

    private async Task<List<Puzzle>> LoadTheme(string theme)
    {
        try
        {
            var list = Puzzle.ParseAll(await http.GetStringAsync($"puzzles/{theme}.tsv"));
            if (list.Count > 0) return list;
        }
        catch (Exception) { }
        return (await LoadAsync()).Where(p => p.Themes.Contains(theme)).ToList();
    }

    private Task<List<Puzzle>>? _botLoading;

    /// <summary>Puzzles from your bots' missed chances (wwwroot/bot-puzzles.tsv, from the Arena's mine-puzzles command).</summary>
    public Task<List<Puzzle>> LoadBotPuzzlesAsync() => _botLoading ??= LoadBot();

    private async Task<List<Puzzle>> LoadBot()
    {
        try { return Puzzle.ParseAll(await http.GetStringAsync("bot-puzzles.tsv")); }
        catch (Exception) { return []; }
    }

    private Task<PuzzleRatings>? _ratings;

    /// <summary>Your bots' puzzle ratings from the Arena's puzzles command (wwwroot/puzzle-ratings.json).</summary>
    public Task<PuzzleRatings> BotRatingsAsync() => _ratings ??= LoadRatings();

    private async Task<PuzzleRatings> LoadRatings()
    {
        try { return PuzzleRatings.Parse(await http.GetStringAsync("puzzle-ratings.json")); }
        catch (Exception) { return new PuzzleRatings([]); }
    }
}

public sealed record PuzzleRatings(IReadOnlyList<PuzzleRatings.Row> Players)
{
    public sealed record Row(string Spec, string Name, double Rating, double Margin, int Tried, int Solved);

    public Row? Find(string spec) => Players.FirstOrDefault(p => string.Equals(p.Spec, spec, StringComparison.OrdinalIgnoreCase));

    public static PuzzleRatings Parse(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var rows = new List<Row>();
        foreach (var p in doc.RootElement.GetProperty("players").EnumerateArray())
            rows.Add(new Row(p.GetProperty("spec").GetString() ?? "", p.GetProperty("name").GetString() ?? "",
                p.GetProperty("rating").GetDouble(), p.GetProperty("margin").GetDouble(), p.GetProperty("tried").GetInt32(), p.GetProperty("solved").GetInt32()));
        return new PuzzleRatings(rows);
    }
}

/// <summary>One automatic version test (SPRT): new version vs old, and the answer.</summary>
public sealed record VersionTest(string Date, string New, string Old, string Result, string Verdict, int Games, double? Elo, double? Margin);
