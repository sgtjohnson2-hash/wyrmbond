using System.Collections.Generic;
using System.Linq;
using Wyrmbond.Core;
using Xunit;

public class GlobTests
{
    [Theory]
    [InlineData("fantasycreatures:dragon-red*", "fantasycreatures:dragon-red", true)]
    [InlineData("fantasycreatures:dragon-red*", "fantasycreatures:dragon-flying-red", false)]
    [InlineData("fantasycreatures:*goblin-*", "fantasycreatures:lonehuntergoblin-pelted", true)]
    [InlineData("game:gem-*", "game:gem-emerald-rough", true)]
    [InlineData("ork-*", "fantasycreatures:ork-normal", true)]
    [InlineData("game:redmeat-raw", "redmeat-raw", true)]
    [InlineData("fantasycreatures:ork-*", "game:ork-normal", false)]
    public void Matches(string glob, string code, bool expected) => Assert.Equal(expected, Glob.Match(glob, code));
}

public class TamingTests
{
    readonly TamingSettings cfg = new TamingSettings();

    [Fact]
    public void WildDragonRefusesFoodUntilBeaten()
    {
        var s = new TamingState();
        Assert.Equal(FeedOutcome.NotReceptive, TamingRules.Feed(s, "a", "A", 10, cfg));
        Assert.False(TamingRules.ShouldSubdue(s, 50, 100, cfg));
        Assert.True(TamingRules.ShouldSubdue(s, 30, 100, cfg));
        TamingRules.Subdue(s, 10, cfg);
        Assert.Equal(FeedOutcome.TrustGained, TamingRules.Feed(s, "a", "A", 10, cfg));
    }

    [Fact]
    public void FeedingTooFastDoesNotCount()
    {
        var s = new TamingState();
        TamingRules.Subdue(s, 0, cfg);
        TamingRules.Feed(s, "a", "A", 0, cfg);
        Assert.Equal(FeedOutcome.TooSoon, TamingRules.Feed(s, "a", "A", 0.2, cfg));
        Assert.Equal(cfg.TrustPerFeeding, s.Trust);
    }

    [Fact]
    public void EnoughSpacedFeedingsBond()
    {
        var s = new TamingState();
        TamingRules.Subdue(s, 0, cfg);
        double t = 0; FeedOutcome last = FeedOutcome.NotReceptive; int n = 0;
        while (last != FeedOutcome.Bonded && n < 50) { last = TamingRules.Feed(s, "uid1", "Bill", t, cfg); t += cfg.FeedCooldownHours; n++; }
        Assert.Equal(FeedOutcome.Bonded, last);
        Assert.Equal(9, n); // 100 trust / 12 per feeding
        Assert.True(s.Tamed);
        Assert.Equal("uid1", s.OwnerUid);
        Assert.Equal(FeedOutcome.NotOwner, TamingRules.Feed(s, "uid2", "X", t + 5, cfg));
    }

    [Fact]
    public void NeglectedDragonGoesWild()
    {
        var s = new TamingState { Tamed = true, OwnerUid = "a", Loyalty = 100 };
        TamingRules.Decay(s, 0, cfg);
        Assert.False(TamingRules.Decay(s, 10, cfg));
        Assert.Equal(50, s.Loyalty, 3);
        Assert.True(TamingRules.Decay(s, 21, cfg));
        Assert.False(s.Tamed);
        Assert.Null(s.OwnerUid);
    }

    [Fact]
    public void UnfinishedTamingFades()
    {
        var s = new TamingState { Trust = 30 };
        TamingRules.Decay(s, 0, cfg);
        TamingRules.Decay(s, 1, cfg);
        Assert.Equal(15, s.Trust, 3);
    }
}

public class FlightTests
{
    readonly FlightSettings cfg = new FlightSettings();

    [Fact]
    public void JumpTakesOffAndCtrlLands()
    {
        var st = new FlightState { Stamina = 100 };
        var o = FlightModel.Step(new RiderInput { Ascend = true }, st, true, 0, 0.05, cfg);
        Assert.True(o.Flying);
        Assert.True(o.Up);
        st.Flying = true; st.Stamina = o.Stamina;
        o = FlightModel.Step(new RiderInput { Descend = true }, st, true, 0, 0.05, cfg);
        Assert.False(o.Flying);
    }

    [Fact]
    public void NoTakeoffWhenTired()
    {
        var o = FlightModel.Step(new RiderInput { Ascend = true }, new FlightState { Stamina = 2 }, true, 0, 0.05, cfg);
        Assert.False(o.Flying);
    }

    [Fact]
    public void ExhaustedDragonSinks()
    {
        var o = FlightModel.Step(new RiderInput { Ascend = true }, new FlightState { Flying = true, Stamina = 0.01 }, false, 0, 1, cfg);
        Assert.True(o.Exhausted);
        Assert.False(o.Up);
        Assert.True(o.Down);
    }

    [Fact]
    public void ForwardFollowsYaw()
    {
        var o = FlightModel.Step(new RiderInput { Forward = true }, new FlightState { Stamina = 50 }, true, 0, 0.05, cfg);
        Assert.Equal(0, o.MoveX, 6);
        Assert.True(o.MoveZ > 0);
        o = FlightModel.Step(new RiderInput { Forward = true }, new FlightState { Stamina = 50 }, true, System.Math.PI / 2, 0.05, cfg);
        Assert.True(o.MoveX > 0);
    }
}

public class WarbandTests
{
    readonly WarbandSettings cfg = new WarbandSettings();

    static Fighter F(long id, double x, bool gob = false, double hp = 12, long target = 0, double tx = 0) =>
        new Fighter { Id = id, X = x, MaxHealth = hp, IsGoblin = gob, TargetId = target, TargetX = tx };

    [Fact]
    public void GroupsByChainedDistance()
    {
        var bands = WarbandRules.Group(new List<Fighter> { F(1, 0), F(2, 20), F(3, 40), F(4, 200) }, cfg);
        Assert.Equal(2, bands.Count);
        Assert.Contains(bands, b => b.Members.Count == 3);
    }

    [Fact]
    public void OrkLeadsGoblins()
    {
        var leader = WarbandRules.PickLeader(new List<Fighter> { F(1, 0, gob: true, hp: 20), F(2, 0, hp: 12) });
        Assert.Equal(2, leader.Id);
    }

    [Fact]
    public void StragglersRally()
    {
        var band = WarbandRules.Group(new List<Fighter> { F(1, 0, hp: 15), F(2, 15), F(3, 3) }, cfg)[0];
        var orders = WarbandRules.Decide(band, new BandMemory(), 0, cfg);
        Assert.Single(orders);
        Assert.Equal(OrderKind.Rally, orders[0].Kind);
        Assert.Equal(2, orders[0].FighterId);
    }

    [Fact]
    public void ComradesJoinFightAndGoblinsWait()
    {
        var band = WarbandRules.Group(new List<Fighter> { F(1, 0, hp: 15, target: 99, tx: 20), F(2, 5), F(3, 6, gob: true) }, cfg)[0];
        var orders = WarbandRules.Decide(band, new BandMemory(), 0, cfg);
        Assert.Contains(orders, o => o.FighterId == 2 && o.Kind == OrderKind.JoinFight && o.TargetId == 99);
        Assert.Contains(orders, o => o.FighterId == 3 && o.Kind == OrderKind.HoldBack);
    }

    [Fact]
    public void GoblinsChargeOnceOrkCloses()
    {
        var band = WarbandRules.Group(new List<Fighter> { F(1, 18, hp: 15, target: 99, tx: 20), F(3, 10, gob: true) }, cfg)[0];
        var orders = WarbandRules.Decide(band, new BandMemory(), 0, cfg);
        Assert.Contains(orders, o => o.FighterId == 3 && o.Kind == OrderKind.JoinFight);
    }

    [Fact]
    public void BandRoutsAfterHeavyLosses()
    {
        var mem = new BandMemory();
        var all = new List<Fighter> { F(1, 0, hp: 15, target: 99, tx: 5), F(2, 2, target: 99, tx: 5), F(3, 3, target: 99, tx: 5), F(4, 4, target: 99, tx: 5) };
        WarbandRules.Decide(WarbandRules.Group(all, cfg)[0], mem, 0, cfg);
        Assert.True(mem.Engaged);
        var left = new List<Fighter> { F(1, 0, hp: 15, target: 99, tx: 5), F(2, 2, target: 99, tx: 5) };
        var orders = WarbandRules.Decide(WarbandRules.Group(left, cfg)[0], mem, 5, cfg);
        Assert.All(orders, o => Assert.Equal(OrderKind.Rout, o.Kind));
        Assert.Equal(2, orders.Count);
        // Still routing a few seconds later, back to normal after RoutSeconds.
        Assert.All(WarbandRules.Decide(WarbandRules.Group(left, cfg)[0], mem, 10, cfg), o => Assert.Equal(OrderKind.Rout, o.Kind));
        Assert.DoesNotContain(WarbandRules.Decide(WarbandRules.Group(left, cfg)[0], mem, 40, cfg), o => o.Kind == OrderKind.Rout);
    }

    [Fact]
    public void LosingTheLeaderBreaksTheBand()
    {
        var mem = new BandMemory();
        var all = new List<Fighter> { F(1, 0, hp: 20, target: 99), F(2, 2, target: 99), F(3, 3, target: 99) };
        WarbandRules.Decide(WarbandRules.Group(all, cfg)[0], mem, 0, cfg);
        var orders = WarbandRules.Decide(WarbandRules.Group(all.Skip(1).ToList(), cfg)[0], mem, 1, cfg);
        Assert.All(orders, o => Assert.Equal(OrderKind.Rout, o.Kind));
    }
}

public class BargainAndLairTests
{
    [Fact]
    public void TributeHasValue()
    {
        var cfg = new BargainSettings();
        Assert.Equal(6, BargainRules.ValueOf("game:gem-diamond-rough", cfg));
        Assert.Equal(0, BargainRules.ValueOf("game:stick", cfg));
        Assert.Equal(cfg.MaxFavor, BargainRules.AddTribute(cfg.MaxFavor - 1, 6, cfg));
    }

    [Fact]
    public void AsksMatchFavor()
    {
        var cfg = new BargainSettings();
        Assert.Null(BargainRules.Choose(1, false, cfg));
        Assert.Equal(BargainAsk.Rumor, BargainRules.Choose(cfg.AskCost, true, cfg));
        Assert.Equal(BargainAsk.WingOath, BargainRules.Choose(cfg.WingOathCost, true, cfg));
    }

    [Theory]
    [InlineData(0, -10, "north")]
    [InlineData(10, 0, "east")]
    [InlineData(0, 10, "south")]
    [InlineData(-10, -10, "north-west")]
    public void Compass(double dx, double dz, string expected) => Assert.Equal(expected, BargainRules.Compass(dx, dz));

    [Fact]
    public void LairsKeepTheirDistance()
    {
        var existing = new[] { (0.0, 0.0) };
        Assert.False(LairRules.CanClaim(100, 100, existing, 1, 6, 400));
        Assert.True(LairRules.CanClaim(500, 0, existing, 1, 6, 400));
        Assert.False(LairRules.CanClaim(5000, 0, existing, 6, 6, 400));
    }
}
