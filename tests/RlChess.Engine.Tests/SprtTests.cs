namespace RlChess.Engine.Tests;

public class SprtTests
{
    [Fact]
    public void ClearlyBetterPassesQuickly()
    {
        var s = new Sprt(0, 10);
        var rng = new Random(1);
        // New version scores ~75% per game.
        while (s.Result == Sprt.Outcome.Running && s.Games < 2000)
            s.AddPair(rng.NextDouble() < 0.75 ? 1 : 0, rng.NextDouble() < 0.75 ? 1 : 0.5);
        Assert.Equal(Sprt.Outcome.Better, s.Result);
        Assert.True(s.Games < 200, $"took {s.Games} games");
        Assert.Contains("is better", s.Verdict("New", "Old"));
    }

    [Fact]
    public void EqualVersionsFailEventually()
    {
        var s = new Sprt(0, 10);
        var rng = new Random(2);
        while (s.Result == Sprt.Outcome.Running && s.Games < 20000)
        {
            double Game() => rng.Next(3) * 0.5;
            s.AddPair(Game(), Game());
        }
        Assert.Equal(Sprt.Outcome.NotBetter, s.Result);
        Assert.Contains("not better", s.Verdict("New", "Old"));
    }

    [Fact]
    public void WorseIsCalledWorse()
    {
        var s = new Sprt(0, 10);
        for (int i = 0; i < 100; i++) s.AddPair(0, i % 3 == 0 ? 0.5 : 0);
        Assert.Equal(Sprt.Outcome.NotBetter, s.Result);
        Assert.Contains("worse", s.Verdict("New", "Old"));
    }

    [Fact]
    public void PentanomialCountsPairs()
    {
        var s = new Sprt();
        s.AddPair(1, 1); s.AddPair(1, 0.5); s.AddPair(0, 1); s.AddPair(0, 0.5); s.AddPair(0, 0);
        Assert.Equal(new[] { 1, 1, 1, 1, 1 }, s.Pentanomial);
        Assert.Equal(10, s.Games);
        Assert.Equal(0.5, s.Score);
    }
}
