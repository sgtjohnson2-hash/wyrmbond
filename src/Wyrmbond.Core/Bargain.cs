using System;
using System.Collections.Generic;

namespace Wyrmbond.Core
{
    public class BargainSettings
    {
        /// <summary>Item code glob -> favor per item. The item is taken; nothing is given back but words and company.</summary>
        public Dictionary<string, int> TributeValues = new Dictionary<string, int>
        {
            { "game:gem-*", 6 },
            { "game:ingot-gold", 5 },
            { "game:ingot-silver", 3 },
            { "game:nugget-nativegold", 2 },
            { "game:nugget-nativesilver", 1 },
            { "game:gear-temporal", 8 },
            { "game:metalbit-gold", 1 },
        };
        /// <summary>Favor spent to ask the dragon what it knows (lairs, warbands).</summary>
        public int AskCost = 4;
        /// <summary>Favor spent for the dragon to fly at your side for a while.</summary>
        public int WingOathCost = 30;
        public double WingOathHours = 24;
        public int MaxFavor = 200;
    }

    public enum BargainAsk { Rumor, WingOath }

    public static class BargainRules
    {
        public static int ValueOf(string itemCode, BargainSettings cfg)
        {
            if (itemCode == null) return 0;
            foreach (var kv in cfg.TributeValues) if (Glob.Match(kv.Key, itemCode)) return kv.Value;
            return 0;
        }

        public static int AddTribute(int favor, int value, BargainSettings cfg) => Math.Min(cfg.MaxFavor, favor + Math.Max(0, value));

        /// <summary>Picks what the player can afford: an oath if they have enough favor, else a rumor, else nothing.</summary>
        public static BargainAsk? Choose(int favor, bool wantsOath, BargainSettings cfg)
        {
            if (wantsOath && favor >= cfg.WingOathCost) return BargainAsk.WingOath;
            if (favor >= cfg.AskCost) return BargainAsk.Rumor;
            return null;
        }

        public static int Cost(BargainAsk ask, BargainSettings cfg) => ask == BargainAsk.WingOath ? cfg.WingOathCost : cfg.AskCost;

        /// <summary>Compass words for a direction, e.g. "north-east". dx east, dz south (game axes).</summary>
        public static string Compass(double dx, double dz)
        {
            double ang = Math.Atan2(dx, -dz) * 180 / Math.PI; // 0 = north, 90 = east
            if (ang < 0) ang += 360;
            string[] names = { "north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west" };
            return names[(int)Math.Round(ang / 45) % 8];
        }
    }

    public static class LairRules
    {
        public static bool CanClaim(double x, double z, IEnumerable<(double X, double Z)> existing, int existingCount, int maxLairs, double minSpacing)
        {
            if (maxLairs > 0 && existingCount >= maxLairs) return false;
            foreach (var e in existing)
            {
                double dx = e.X - x, dz = e.Z - z;
                if (dx * dx + dz * dz < minSpacing * minSpacing) return false;
            }
            return true;
        }
    }
}
