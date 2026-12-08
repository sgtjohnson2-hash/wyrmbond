using Wyrmbond.Core;
using Xunit;

namespace Wyrmbond.Tests
{
    public class OrderRelationTests
    {
        static readonly OrderRelationSettings S = new();

        [Fact]
        public void ContactStartsWary()
        {
            var t = new OrderTies();
            Assert.True(OrderRelations.Contact(t, 1, S));
            Assert.Equal(S.StartStanding, t.Standing);
            Assert.False(OrderRelations.Contact(t, 2, S));
            Assert.False(t.Feud);
        }

        [Fact]
        public void BloodDebtStartsFeudAndKillsPayItBack()
        {
            var t = new OrderTies();
            OrderRelations.Contact(t, 0, S);
            for (int i = 0; i < S.FeudAtBloodDebt; i++) OrderRelations.OrkKilledByOrder(t, 1, S);
            Assert.True(t.Feud);
            Assert.True(OrderRelations.Hostile(t, S));
            for (int i = 0; i < S.FeudAtBloodDebt; i++) OrderRelations.OrderKilledByOrk(t, 2, S);
            Assert.Equal(0, t.BloodDebt);
            // Still too low to make peace until standing drifts back up.
            for (int d = 0; d < 60 && t.Feud; d++) OrderRelations.Day(t, 1, 0, 3 + d, S);
            Assert.False(t.Feud);
        }

        [Fact]
        public void EnvoyOnlyAtPeaceWithSurplus()
        {
            var t = new OrderTies();
            Assert.Equal(OrderIntent.None, OrderRelations.Decide(t, 20, true, 10, 0.1, S));
            OrderRelations.Contact(t, 0, S);
            Assert.Equal(OrderIntent.Envoy, OrderRelations.Decide(t, 2, true, 10, 0.9, S));
            Assert.Equal(OrderIntent.None, OrderRelations.Decide(t, 2, false, 10, 0.9, S));
            t.LastEnvoyDays = 9;
            Assert.Equal(OrderIntent.None, OrderRelations.Decide(t, 2, true, 10, 0.9, S));
        }

        [Fact]
        public void FeudCallsBattleWhenStrongEnough()
        {
            var t = new OrderTies();
            OrderRelations.Contact(t, 0, S);
            OrderRelations.OrderDeclares(t, "war", 1, S);
            Assert.True(t.Feud);
            Assert.Equal(OrderIntent.Battle, OrderRelations.Decide(t, S.BattleMinWarriors, false, 10, 0.9, S));
            Assert.Equal(OrderIntent.Raid, OrderRelations.Decide(t, 2, false, 10, 0.1, S));
            t.LastBattleDays = 9;
            Assert.NotEqual(OrderIntent.Battle, OrderRelations.Decide(t, 50, false, 10, 0.9, S));
        }

        [Fact]
        public void TruceTakesOnlyWhenLittleBloodOwed()
        {
            var t = new OrderTies();
            OrderRelations.Contact(t, 0, S);
            OrderRelations.OrkKilledByOrder(t, 1, S);
            OrderRelations.OrkKilledByOrder(t, 1, S);
            OrderRelations.OrderDeclares(t, "truce", 2, S);
            Assert.Equal(2, t.BloodDebt);
            OrderRelations.OrderKilledByOrk(t, 3, S);
            OrderRelations.OrderDeclares(t, "truce", 4, S);
            Assert.Equal(0, t.BloodDebt);
        }

        [Fact]
        public void TradeAnswersMoveStanding()
        {
            var t = new OrderTies();
            OrderRelations.Contact(t, 0, S);
            double s0 = t.Standing;
            OrderRelations.EnvoyAnswered(t, "accept", 1, S);
            Assert.True(t.Standing > s0);
            OrderRelations.EnvoyAnswered(t, "attack", 1, S);
            Assert.Equal(1, t.BloodDebt);
            Assert.Equal(1, t.EnvoysAttacked);
        }
    }
}
