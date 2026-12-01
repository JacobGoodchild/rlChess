namespace RlChess.Engine;

/// <summary>
/// How strong Stockfish should play when used as a reference opponent.
/// Either a calibrated rating (<see cref="Elo"/>, using Stockfish's UCI_LimitStrength + UCI_Elo,
/// valid 1320 to 3190), or an uncalibrated <see cref="SkillLevel"/> (0 to 20) for weaker play.
/// </summary>
public sealed record StockfishStrength
{
    public const int MinElo = 1320, MaxElo = 3190;
    public const int MinSkill = 0, MaxSkill = 20;

    /// <summary>The most Stockfish may think about one move (it's told to stop then).</summary>
    public static readonly TimeSpan DefaultMaxMoveTime = TimeSpan.FromSeconds(1);

    public int? Elo { get; private init; }
    public int? SkillLevel { get; private init; }

    /// <summary>
    /// A fixed think time for every move (null = let Stockfish decide, which is usually much quicker:
    /// it gets a small pretend clock and its own time management stops early when the move is clear).
    /// </summary>
    public TimeSpan? MoveTime { get; init; }

    /// <summary>The cap when Stockfish decides for itself (see <see cref="MoveTime"/>).</summary>
    public TimeSpan MaxMoveTime { get; init; } = DefaultMaxMoveTime;

    /// <summary>A calibrated strength (clamped to 1320–3190).</summary>
    public static StockfishStrength AtElo(int elo) => new() { Elo = Math.Clamp(elo, MinElo, MaxElo) };

    /// <summary>An uncalibrated skill level (clamped to 0–20). No rating can be inferred from games against it.</summary>
    public static StockfishStrength AtSkill(int level) => new() { SkillLevel = Math.Clamp(level, MinSkill, MaxSkill) };

    public bool IsCalibrated => Elo is not null;

    /// <summary>"Stockfish 1500" or "Stockfish skill 5 (uncalibrated)".</summary>
    public override string ToString() => Elo is int e ? $"Stockfish {e}" : $"Stockfish skill {SkillLevel} (uncalibrated)";

    /// <summary>The UCI commands that set this strength (sent before each search, so one engine can switch levels).</summary>
    public IReadOnlyList<string> SetupCommands() => Elo is int e
        ?
        [
            "setoption name Skill Level value 20",
            "setoption name UCI_LimitStrength value true",
            $"setoption name UCI_Elo value {e}",
        ]
        :
        [
            "setoption name UCI_LimitStrength value false",
            $"setoption name Skill Level value {SkillLevel}",
        ];

    /// <summary>
    /// The UCI "go" command for one move: a fixed "movetime" if <see cref="MoveTime"/> is set, otherwise a
    /// small pretend clock (5 s + 0.05 s a move) so Stockfish spends roughly 0.1–0.7 s, less when it's obvious.
    /// Callers also send "stop" after <see cref="MaxMoveTime"/> as a hard cap.
    /// </summary>
    public string GoCommand() => MoveTime is TimeSpan t
        ? $"go movetime {Math.Max(1, (int)t.TotalMilliseconds)}"
        : "go wtime 5000 btime 5000 winc 50 binc 50";

    /// <summary>How long to let a search run before sending "stop".</summary>
    public TimeSpan StopAfter => MoveTime is TimeSpan t ? t + TimeSpan.FromSeconds(1) : MaxMoveTime;

    /// <summary>Reads Stockfish's "bestmove e2e4 ponder e7e5" answer. False for "bestmove (none)" or anything unreadable.</summary>
    public static bool TryParseBestMove(string line, Position position, out Move move)
    {
        move = Move.None;
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[0] == "bestmove" && Notation.TryParseUci(position, parts[1], out move);
    }
}
