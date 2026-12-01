namespace RlChess.Engine.Players;

/// <summary>
/// A player that limits its own thinking (e.g. Stockfish as a reference opponent, which never thinks
/// more than about a second). The website's think-time limit isn't applied to it, because time it
/// spends waiting (for its engine to download, or for a free engine on a busy Arena page) isn't
/// thinking and mustn't lose it the game. A real game clock still applies.
/// </summary>
public interface IKeepsOwnTime
{
}
