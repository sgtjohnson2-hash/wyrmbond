using System.Linq;
using Wyrmbond.Core;
using Xunit;

namespace Wyrmbond.Tests
{
    public class DragonTests
    {
        static readonly DragonSettings Cfg = new DragonSettings();

        [Fact]
        public void HurtLowersOpinionAndTributeRaisesIt()
        {
            var s = new DragonMindState();
            DragonRules.Hurt(s, "p1", 20, Cfg.OpinionPerDamage, Cfg);
            Assert.Equal(-30, DragonRules.OpinionOf(s, "p1"));
            DragonRules.Tribute(s, "p1", 5, Cfg);
            Assert.Equal(-10, DragonRules.OpinionOf(s, "p1"));
            DragonRules.Hurt(s, "p1", 200, Cfg.OpinionPerDamage, Cfg);
            Assert.Equal(-100, DragonRules.OpinionOf(s, "p1"));
        }

        [Fact]
        public void HealingOrNegativeDamageNeverRaisesOpinion()
        {
            var s = new DragonMindState();
            DragonRules.Hurt(s, "p1", -5, Cfg.OpinionPerDamage, Cfg);
            Assert.Equal(0, DragonRules.OpinionOf(s, "p1"));
        }

        [Fact]
        public void AttitudeThresholds()
        {
            Assert.Equal(Attitude.Grudge, DragonRules.AttitudeOf(-50, false, Cfg));
            Assert.Equal(Attitude.Wary, DragonRules.AttitudeOf(-20, false, Cfg));
            Assert.Equal(Attitude.Neutral, DragonRules.AttitudeOf(0, false, Cfg));
            Assert.Equal(Attitude.Respect, DragonRules.AttitudeOf(40, false, Cfg));
            Assert.Equal(Attitude.Bonded, DragonRules.AttitudeOf(-90, true, Cfg));
        }

        [Fact]
        public void OpinionsFadeSlowlyAndVanishAtZero()
        {
            var s = new DragonMindState();
            DragonRules.Change(s, "a", -60, Cfg);
            DragonRules.Change(s, "b", 1, Cfg);
            DragonRules.Decay(s, 10, Cfg); // first call only sets the clock
            DragonRules.Decay(s, 20, Cfg);
            Assert.Equal(-50, DragonRules.OpinionOf(s, "a"));
            Assert.False(s.Opinions.ContainsKey("b"));
        }

        [Fact]
        public void MaxRememberedForgetsWeakestFeeling()
        {
            var cfg = new DragonSettings { MaxRemembered = 2 };
            var s = new DragonMindState();
            DragonRules.Change(s, "a", -80, cfg);
            DragonRules.Change(s, "b", 5, cfg);
            DragonRules.Change(s, "c", 30, cfg);
            Assert.Equal(2, s.Opinions.Count);
            Assert.False(s.Opinions.ContainsKey("b"));
        }

        [Theory]
        [InlineData("fantasycreatures:dragon-red", "red")]
        [InlineData("fantasycreatures:dragon-flying-red", "red")]
        [InlineData("fantasycreatures:dragon-sapphire", "sapphire")]
        public void KindIgnoresFlyingForm(string code, string kind) => Assert.Equal(kind, DragonRules.KindOf(code));

        [Fact]
        public void GroundCodeOfFlyingForm() => Assert.Equal("fantasycreatures:dragon-red", DragonRules.GroundCode("fantasycreatures:dragon-flying-red"));

        [Fact]
        public void PairingNeedsSameKindOppositeSexBothFreeAndAdult()
        {
            Assert.True(DragonRules.CanPair("red", "m", false, false, "red", "f", false, false));
            Assert.False(DragonRules.CanPair("red", "m", false, false, "blue", "f", false, false));
            Assert.False(DragonRules.CanPair("red", "m", false, false, "red", "m", false, false));
            Assert.False(DragonRules.CanPair("red", "m", true, false, "red", "f", false, false));
            Assert.False(DragonRules.CanPair("red", "m", false, true, "red", "f", false, false));
        }

        [Fact]
        public void LayingNeedsFoodMateAndTime()
        {
            var s = new DragonMindState { Sex = "f", MateId = 5, Food = 100 };
            Assert.False(DragonRules.ReadyToLay(s, 10, true, Cfg));
            s.Food = 250;
            Assert.False(DragonRules.ReadyToLay(s, 10, false, Cfg));
            Assert.True(DragonRules.ReadyToLay(s, 10, true, Cfg));
            int n = DragonRules.Lay(s, 10, Cfg);
            Assert.Equal(2, n);
            Assert.Equal(10, s.Food);
            Assert.False(DragonRules.ReadyToLay(s, 12, true, Cfg));
            s.Food = 130;
            Assert.True(DragonRules.ReadyToLay(s, 18, true, Cfg));
            Assert.Equal(1, DragonRules.Lay(s, 18, Cfg));
        }

        [Fact]
        public void MalesDoNotLay()
        {
            var s = new DragonMindState { Sex = "m", MateId = 5, Food = 1000 };
            Assert.False(DragonRules.ReadyToLay(s, 100, true, Cfg));
        }

        [Fact]
        public void EggOnlyWarmsWhenWarm()
        {
            double w = DragonRules.Warm(0, 3, false);
            Assert.Equal(0, w);
            w = DragonRules.Warm(w, 3, true);
            Assert.False(DragonRules.ShouldHatch(w, Cfg));
            w = DragonRules.Warm(w, 2, true);
            Assert.True(DragonRules.ShouldHatch(w, Cfg));
        }

        [Fact]
        public void GrowthScalesFromHatchlingToAdult()
        {
            Assert.Equal(0, DragonRules.Age(10, 10, 12));
            Assert.Equal(0.5, DragonRules.Age(10, 16, 12));
            Assert.Equal(1, DragonRules.Age(10, 40, 12));
            Assert.Equal(Cfg.HatchlingSize, DragonRules.SizeAt(0, Cfg), 6);
            Assert.Equal(1, DragonRules.SizeAt(1, Cfg), 6);
        }

        [Theory]
        [InlineData("Give back my egg!", DragonSpeech.Topic.Egg)]
        [InlineData("I come in peace", DragonSpeech.Topic.Peace)]
        [InlineData("where is your gold", DragonSpeech.Topic.Hoard)]
        [InlineData("Who are you?", DragonSpeech.Topic.Name)]
        [InlineData("Hail, Vyryth", DragonSpeech.Topic.Name)]
        [InlineData("hello there", DragonSpeech.Topic.Greet)]
        [InlineData("begone, beast", DragonSpeech.Topic.Leave)]
        [InlineData("nice weather", DragonSpeech.Topic.Unknown)]
        public void SpeechTopics(string msg, DragonSpeech.Topic topic) => Assert.Equal(topic, DragonSpeech.Classify(msg, "Vyryth"));

        [Fact]
        public void NamesAreStablePerSeed()
        {
            Assert.Equal(DragonNames.Make(12345, true), DragonNames.Make(12345, true));
            Assert.NotEqual(DragonNames.Make(1, false), DragonNames.Make(987654, false));
        }
    }
}
