using System.Collections.Generic;
using System.Linq;
using Wyrmbond.Core;
using Xunit;

public class ClanTests
{
    readonly ClanSettings s = new ClanSettings();

    [Fact]
    public void TerritoryGrowsWithPopulation()
    {
        var small = new ClanState { OffScreen = 4 };
        var big = new ClanState { OffScreen = 100 };
        Assert.True(ClanRules.TerritoryRadius(big, s) > ClanRules.TerritoryRadius(small, s));
        Assert.True(ClanRules.TerritoryRadius(new ClanState { OffScreen = 100000 }, s) > 1000); // no limit by default
        var capped = new ClanSettings { TerritoryMax = 160 };
        Assert.True(ClanRules.TerritoryRadius(new ClanState { OffScreen = 100000 }, capped) <= 160);
    }

    [Fact]
    public void FoundingNeedsABandAndSpace()
    {
        var clans = new[] { new ClanState { X = 0, Z = 0 } };
        Assert.False(ClanRules.CanFound(100, 0, clans, 6, s));
        Assert.True(ClanRules.CanFound(1000, 0, clans, 6, s));
        Assert.False(ClanRules.CanFound(1000, 0, clans, 2, s));
    }

    [Fact]
    public void BirthsCostFoodAndMothersRest()
    {
        var c = new ClanState { Food = s.BirthCost * 10 };
        var b = ClanRules.Births(c, new List<long> { 1, 2 }, 1, 0, 10, s);
        Assert.Equal(2, b.Count);
        Assert.Equal(s.BirthCost * 8, c.Food, 3);
        Assert.Empty(ClanRules.Births(c, new List<long> { 1, 2 }, 1, 0, 11, s));
        Assert.Equal(2, ClanRules.Births(c, new List<long> { 1, 2 }, 1, 0, 10 + s.MotherCooldownDays, s).Count);
    }

    [Fact]
    public void NoBirthCapByDefault()
    {
        var c = new ClanState { Food = s.BirthCost * 100 };
        var mothers = Enumerable.Range(1, 20).Select(i => (long)i).ToList();
        Assert.Equal(20, ClanRules.Births(c, mothers, 1, 0, 0, s).Count);
    }

    [Fact]
    public void NoClanLimitByDefault()
    {
        var clans = Enumerable.Range(0, 50).Select(i => new ClanState { X = i * 1000 }).ToList();
        Assert.True(ClanRules.CanFound(-5000, 0, clans, 6, s));
    }

    [Fact]
    public void NoFoodNoChildren()
    {
        var c = new ClanState { Food = s.BirthCost - 1 };
        Assert.Empty(ClanRules.Births(c, new List<long> { 1 }, 1, 0, 0, s));
    }

    [Fact]
    public void NoFatherNoChildren()
    {
        var c = new ClanState { Food = 99999 };
        Assert.Empty(ClanRules.Births(c, new List<long> { 1 }, 0, 0, 0, s));
    }

    [Fact]
    public void OffScreenMembersBreedToo()
    {
        var c = new ClanState { Food = 99999, OffScreen = 40 };
        var b = ClanRules.Births(c, new List<long>(), 2, 40, 0, s);
        Assert.Single(b);
        Assert.Equal(0, b[0]);
    }

    [Fact]
    public void HungerKillsOffScreenFirst()
    {
        var c = new ClanState { OffScreen = 10, Bodied = new List<long> { 1, 2 }, Food = 0 };
        int died = ClanRules.Upkeep(c, 1, s, out int bodied);
        Assert.True(died > 0);
        Assert.Equal(0, bodied);
        Assert.Equal(10 - died, c.OffScreen);
    }

    [Fact]
    public void FedClanLosesNoOne()
    {
        var c = new ClanState { OffScreen = 10, Food = 10000 };
        Assert.Equal(0, ClanRules.Upkeep(c, 1, s, out _));
        Assert.Equal(10000 - 10 * s.UpkeepPerMemberPerDay, c.Food, 3);
    }

    [Fact]
    public void BloodlustSendsRaidersAtNearestRival()
    {
        var a = new ClanState { Id = 1, X = 0, Z = 0, OffScreen = 10, Bloodlust = 100 };
        var near = new ClanState { Id = 2, X = 300, Z = 0, OffScreen = 5 };
        var far = new ClanState { Id = 3, X = 600, Z = 0, OffScreen = 5 };
        Assert.Equal(ClanIntent.Raid, ClanRules.DecideWar(a, new[] { a, near, far }, s, out var t));
        Assert.Equal(2, t.Id);
        a.AtWarWith = 3;
        ClanRules.DecideWar(a, new[] { a, near, far }, s, out t);
        Assert.Equal(3, t.Id);
    }

    [Fact]
    public void AloneAndBigTheyTurnOnEachOther()
    {
        var a = new ClanState { Id = 1, OffScreen = s.SplitMinSize, Bloodlust = 120 };
        Assert.Equal(ClanIntent.Split, ClanRules.DecideWar(a, new[] { a }, s, out _));
        var small = new ClanState { Id = 1, OffScreen = 3, Bloodlust = 120 };
        Assert.Equal(ClanIntent.Settle, ClanRules.DecideWar(small, new[] { small }, s, out _));
    }

    [Fact]
    public void CalmClanStaysHome()
    {
        var a = new ClanState { Id = 1, Bloodlust = 50 };
        Assert.Equal(ClanIntent.Settle, ClanRules.DecideWar(a, new[] { a, new ClanState { Id = 2, OffScreen = 3 } }, s, out _));
    }

    [Fact]
    public void CampPlanHasTotemPalisadeWithGatesAndBoundary()
    {
        var plan = CampPlanner.Plan(25, 60, s);
        Assert.Equal(3, plan.Count(p => p.Part == "totem"));
        Assert.Contains(plan, p => p.Part == "palisade");
        Assert.DoesNotContain(plan, p => p.Part == "palisade" && p.Dz == 0 && p.Dx == s.PalisadeRadius);
        Assert.Equal(2 * 15, plan.Count(p => p.Part == "hut")); // 2 huts, 8+8 logs minus a doorway
    }

    [Fact]
    public void RuinCellFound()
    {
        var hits = Enumerable.Range(0, 20).Select(i => (30 + i % 5, -20 + i / 5)).ToList();
        hits.Add((-40, 40));
        var cell = RuinRules.BestCell(hits);
        Assert.NotNull(cell);
        Assert.InRange(cell.Value.dx, 24, 40);
        Assert.Null(RuinRules.BestCell(new[] { (1, 1) }));
    }
}
