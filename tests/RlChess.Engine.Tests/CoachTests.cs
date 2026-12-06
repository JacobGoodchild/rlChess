using RlChess.Engine.Coach;

namespace RlChess.Engine.Tests;

public class CoachTests
{
    /// <summary>
    /// A stand-in for Stockfish: score = material for the side to move plus the best capture it can make
    /// (by static exchange); best move = that capture, else the first legal move; the second line is 3 pawns worse.
    /// </summary>
    private sealed class MaterialEngine : IAnalysisEngine
    {
        public string Name => "material";
        public int Calls;
        public Task<PositionEval> AnalyseAsync(Position p, AnalysisLimit limit, Action<PositionEval>? progress, CancellationToken ct)
        {
            Calls++;
            if (PlayerAnalysis.Finished(p) is { } done) return Task.FromResult(done);
            Move best = p.GetLegalMoves()[0];
            int gain = 0;
            foreach (var m in p.GetLegalMoves().Where(m => m.IsCapture))
            {
                int see = Board.See(p, m);
                if (see > gain) { gain = see; best = m; }
            }
            int cp = 100 * (Board.Balance(p, p.SideToMove) + gain);
            var second = limit.Lines >= 2 ? EvalScore.FromCentipawns(cp - 300) : (EvalScore?)null;
            return Task.FromResult(new PositionEval(EvalScore.FromCentipawns(cp), best, second) { Line = [best] });
        }
    }

    private const string Month = """
        {"games":[
          {"url":"https://www.chess.com/game/live/1","pgn":"[Event \"Live Chess\"]\n[White \"Me\"]\n[Black \"them\"]\n[Result \"0-1\"]\n[TimeControl \"180\"]\n\n1. e4 {[%clk 0:03:00]} 1... e5 {[%clk 0:02:59]} 2. Qh5 {[%clk 0:02:55]} 2... Nc6 {[%clk 0:02:50]} 3. Qxe5+ {[%clk 0:00:09]} 3... Nxe5 {[%clk 0:02:45]} 0-1\n",
           "time_control":"180","end_time":1764950400,"rated":true,"uuid":"u1","time_class":"blitz","rules":"chess",
           "white":{"rating":1550,"result":"resigned","username":"me"},"black":{"rating":1560,"result":"win","username":"them"}},
          {"url":"https://www.chess.com/game/live/2","pgn":"[Event \"x\"]\n\n1. e4 *","time_control":"180","end_time":1764950500,"time_class":"blitz","rules":"chess960",
           "white":{"rating":1550,"result":"win","username":"me"},"black":{"rating":1560,"result":"resigned","username":"x"}},
          {"url":"https://www.chess.com/game/live/3","pgn":"[Event \"x\"]\n\n1. e4 e5 *","time_control":"60","end_time":1764950600,"uuid":"u3","time_class":"bullet","rules":"chess",
           "white":{"rating":1600,"result":"agreed","username":"other"},"black":{"rating":1610,"result":"agreed","username":"ME"}}
        ]}
        """;

    [Fact]
    public void ChessCom_ReadsStandardGamesFromThePlayersSide()
    {
        var games = ChessCom.ParseMonth(Month, "me");
        Assert.Equal(2, games.Count); // chess960 skipped
        var g = games[0];
        Assert.Equal("u1", g.Id);
        Assert.Equal(Color.White, g.Me);
        Assert.Equal("them", g.Opponent);
        Assert.Equal(0, g.Score);
        Assert.Equal(TimeClass.Blitz, g.TimeClass);
        Assert.Equal("3+0", g.TimeControlText);
        Assert.Equal(Color.Black, games[1].Me); // username match ignores case
        Assert.Equal(0.5, games[1].Score);
        Assert.Equal(TimeClass.Bullet, games[1].TimeClass);
        // Stored and read back unchanged.
        Assert.Equal(g, CoachGameInfo.FromJson(g.ToJson()));
    }

    [Fact]
    public void ChessCom_ArchivesNewestFirst()
    {
        var list = ChessCom.ParseArchives("""{"archives":["https://x/2026/10","https://x/2026/11"]}""");
        Assert.Equal(["https://x/2026/11", "https://x/2026/10"], list);
    }

    [Theory]
    [InlineData("60", TimeClass.Bullet)]
    [InlineData("120+1", TimeClass.Bullet)]
    [InlineData("180", TimeClass.Blitz)]
    [InlineData("180+2", TimeClass.Blitz)]
    [InlineData("600", TimeClass.Rapid)]
    [InlineData("1/86400", TimeClass.Daily)]
    public void TimeClassFromTimeControl(string tc, TimeClass expected) => Assert.Equal(expected, CoachGameInfo.ClassFor(tc));

    [Fact]
    public void PgnFile_FallbackReadsExportedGames()
    {
        const string file = """
            [Event "Live Chess"]
            [White "Me"]
            [Black "Bob"]
            [Result "1-0"]
            [TimeControl "300+2"]
            [UTCDate "2026.12.01"]
            [UTCTime "20:15:00"]
            [Link "https://www.chess.com/game/live/9"]

            1. e4 e5 2. Qh5 Nc6 3. Bc4 Nf6 4. Qxf7# 1-0

            [Event "Live Chess"]
            [White "Ann"]
            [Black "me"]
            [Result "1-0"]
            [Termination "Ann won on time"]
            [TimeControl "60"]

            1. d4 d5 1-0
            """;
        var games = ChessCom.FromPgnFile(file, "me");
        Assert.Equal(2, games.Count);
        Assert.Equal(1, games[0].Score);
        Assert.Equal(TimeClass.Blitz, games[0].TimeClass);
        Assert.Equal(new DateTime(2026, 12, 1, 20, 15, 0, DateTimeKind.Utc), games[0].EndUtc);
        Assert.Equal(0, games[1].Score);
        Assert.True(games[1].LostOnTime);
    }

    [Fact]
    public void Storage_AnalysisRoundTrips()
    {
        var game = Pgn.Parse("1. e4 e5 2. Nf3 Nc6 *").Game;
        var a = new GameAnalysis { Done = true };
        var p0 = game.PositionAt(0);
        a.Quick.Add(new PositionEval(EvalScore.FromCentipawns(31), Notation.ParseUci(p0, "e2e4")) { Line = [Notation.ParseUci(p0, "e2e4")] });
        a.Quick.Add(null);
        a.Quick.Add(new PositionEval(EvalScore.MateIn(-3), null));
        var p3 = game.PositionAt(3);
        a.Deep[3] = new PositionEval(EvalScore.FromCentipawns(-12), Notation.ParseUci(p3, "b8c6"), EvalScore.FromCentipawns(-40))
        {
            SecondMove = Notation.ParseUci(p3, "g8f6"),
            Line = [Notation.ParseUci(p3, "b8c6"), Notation.ParseUci(game.PositionAt(4), "f1b5")],
        };
        var text = a.Encode();
        var b = GameAnalysis.Decode(text, game)!;
        Assert.True(b.Done);
        Assert.Equal(3, b.Quick.Count);
        Assert.Null(b.Quick[1]);
        Assert.Equal(31, b.Quick[0]!.Score.Centipawns);
        Assert.Equal(-3, b.Quick[2]!.Score.Mate);
        Assert.Equal("f1b5", b.Deep[3].Line[1].ToUci());
        Assert.Equal("g8f6", b.Deep[3].SecondMove?.ToUci());
        Assert.Equal(-40, b.Deep[3].SecondScore?.Centipawns);
        Assert.Equal(text, b.Encode());
    }

    [Fact]
    public void Storage_OtherVersionsAreRejected()
    {
        var game = Pgn.Parse("1. e4 *").Game;
        Assert.Null(GameAnalysis.Decode("v0|1|c10,,,,|", game));
        Assert.Null(GameAnalysis.Decode("garbage", game));
        Assert.NotNull(GameAnalysis.Decode("v1|0||", game));
    }

    [Fact]
    public void SpacedRepetition_IntervalsGrowAndResetOnAMiss()
    {
        var today = new DateOnly(2026, 12, 6);
        var c = ReviewCard.New("p1", today);
        Assert.True(c.IsDue(today));
        c = c.After(true, today);
        Assert.Equal(today.AddDays(1), c.Due);
        c = c.After(true, c.Due);
        Assert.Equal(today.AddDays(1 + 3), c.Due);
        c = c.After(true, c.Due);
        Assert.Equal(today.AddDays(1 + 3 + 7), c.Due);
        c = c.After(true, c.Due);
        Assert.Equal(today.AddDays(1 + 3 + 7 + 21), c.Due);
        var missDay = c.Due;
        c = c.After(false, missDay);
        Assert.Equal(missDay.AddDays(1), c.Due);
        Assert.Equal(0, c.Step);
        Assert.Equal(1, c.Lapses);
        Assert.Equal(c, ReviewCard.Decode(c.Encode()));
        Assert.Null(ReviewCard.Decode("bad"));
    }

    [Fact]
    public async Task EndToEnd_HangingTheQueenIsFoundWithTheClock()
    {
        var info = ChessCom.ParseMonth(Month, "me")[0];
        var pgn = Pgn.Parse(info.Pgn);
        var engine = new MaterialEngine();
        int saves = 0;
        var analysis = await CoachAnalyser.Run(pgn.Game, info.Me, null, engine, CoachBudget.Default, _ => { saves++; return Task.CompletedTask; }, default);
        Assert.True(analysis.Done);
        Assert.Equal(7, analysis.Quick.Count);
        Assert.Contains(4, analysis.Deep.Keys); // Qxe5+ got the deeper look
        Assert.True(saves >= 1);

        // Already done: nothing more to analyse.
        int calls = engine.Calls;
        await CoachAnalyser.Run(pgn.Game, info.Me, analysis, engine, CoachBudget.Default, null, default);
        Assert.Equal(calls, engine.Calls);

        var g = AnalysedGame.Build(info, pgn, analysis, null);
        var f = Assert.Single(g.Findings);
        Assert.Equal(4, f.Ply);
        Assert.Equal("Qxe5+", f.Played);
        Assert.Equal(Leak.HungPiece, f.Cause);
        Assert.Equal(PieceType.Queen, f.Detection.PieceLost);
        Assert.Equal(TimeSpan.FromSeconds(175), f.ClockBefore);
        Assert.Equal(TimeSpan.FromSeconds(166), f.Spent);
        Assert.False(f.Instant);
        Assert.Contains("Nxe5 won it", f.Sentence);
        Assert.NotNull(f.Puzzle); // the engine's best move was 3 pawns better than any other
        Assert.Equal(["coach", "hung-piece"], f.Puzzle!.Themes);
        Assert.Same(f, g.Decisive);

        var report = CoachReport.Build([g]);
        Assert.Equal(Leak.HungPiece, report.Focus?.Leak ?? report.Leaks[0].Leak);
        Assert.Equal("hung-piece", Assert.Single(report.LossCauses).Id);
        Assert.Single(report.Weeks);
    }

    [Fact]
    public void LowTime_ThresholdsScaleWithTheTimeControl()
    {
        Assert.Equal(TimeSpan.FromSeconds(6), CoachThresholds.LowTime(TimeSpan.FromSeconds(60)));
        Assert.Equal(TimeSpan.FromSeconds(18), CoachThresholds.LowTime(TimeSpan.FromSeconds(180)));
        Assert.Equal(TimeSpan.FromSeconds(30), CoachThresholds.LowTime(TimeSpan.FromSeconds(600)));
        Assert.Equal(TimeSpan.FromSeconds(5), CoachThresholds.LowTime(TimeSpan.FromSeconds(30)));
    }
}

public class CoachPgnOwnerTests
{
    [Fact]
    public void MostCommonPlayer_IsTheOneInEveryGame()
    {
        const string pgn = "[White \"alice\"]\n[Black \"Bob\"]\n\n1. e4 e5 1-0\n\n[White \"carol\"]\n[Black \"bob\"]\n\n1. d4 d5 0-1\n";
        Assert.Equal("Bob", RlChess.Engine.Coach.ChessCom.MostCommonPlayer(pgn), StringComparer.OrdinalIgnoreCase);
        Assert.Null(RlChess.Engine.Coach.ChessCom.MostCommonPlayer("no games here"));
    }
}
