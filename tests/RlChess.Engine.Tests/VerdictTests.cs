using RlChess.Engine;
using RlChess.Players;
using Xunit;

namespace RlChess.Engine.Tests;

public class VerdictTests
{
    private static MatchStats Stats(int w, int d, int l)
    {
        var s = new MatchStats();
        for (int i = 0; i < w; i++) s.Add(1);
        for (int i = 0; i < d; i++) s.Add(0.5);
        for (int i = 0; i < l; i++) s.Add(0);
        return s;
    }

    [Fact]
    public void LikelihoodOfSuperiority()
    {
        Assert.Equal(0.5, Stats(5, 10, 5).LikelihoodOfSuperiority, 6);
        Assert.Equal(0.5, Stats(0, 20, 0).LikelihoodOfSuperiority, 6);
        Assert.InRange(Stats(10, 30, 0).LikelihoodOfSuperiority, 0.999, 1);
        Assert.InRange(Stats(12, 0, 8).LikelihoodOfSuperiority, 0.78, 0.82); // (12-8)/sqrt(20) ≈ 0.89σ
        Assert.Equal(0.8413, MatchStats.Phi(1), 3);
    }

    [Fact]
    public void VerdictTexts()
    {
        Assert.StartsWith("Too early", Stats(3, 0, 2).Verdict("A", "B"));
        Assert.StartsWith("A is better", Stats(10, 30, 0).Verdict("A", "B"));
        Assert.StartsWith("B is better", Stats(0, 30, 10).Verdict("A", "B"));
        Assert.StartsWith("Too close", Stats(10, 0, 10).Verdict("A", "B"));
        Assert.StartsWith("A might be better", Stats(12, 0, 8).Verdict("A", "B"));
    }

    [Fact]
    public void RatingsHistoryRoundTrip()
    {
        var h = new RatingsHistory();
        h.Add(new RatingsFile { EngineScale = false, Anchor = "random", Players = [new("random", "Random", 400, 0, 10, .5)] }, new DateTime(2026, 11, 26, 12, 0, 0));
        h.Add(new RatingsFile { EngineScale = true, Anchor = "stockfish:1320", Players = [new("greedy", "Greedy", 640, 80, 10, .5)] }, new DateTime(2026, 12, 1, 9, 30, 0));
        var back = RatingsHistory.Parse(h.ToJson());
        Assert.Equal(2, back.Runs.Count);
        Assert.True(back.Runs[1].EngineScale);
        Assert.Equal(640, back.LastOnScale(true)!.Players[0].Rating);
        Assert.Equal("random", back.LastOnScale(false)!.Anchor);
        Assert.Empty(RatingsHistory.Parse("nonsense").Runs);
    }
}
