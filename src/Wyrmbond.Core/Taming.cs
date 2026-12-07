using System;

namespace Wyrmbond.Core
{
    public class TamingSettings
    {
        /// <summary>A wild dragon beaten to this fraction of its max health yields for a while instead of fighting.</summary>
        public double SubdueHealthFraction = 0.3;
        /// <summary>In-game hours a beaten dragon stays subdued.</summary>
        public double SubdueHours = 1.0;
        /// <summary>Trust gained per accepted feeding.</summary>
        public double TrustPerFeeding = 12;
        /// <summary>In-game hours between feedings that count.</summary>
        public double FeedCooldownHours = 0.5;
        /// <summary>Trust needed to bond.</summary>
        public double TrustToTame = 100;
        /// <summary>Trust an unfinished taming loses per in-game day without food.</summary>
        public double UntamedTrustDecayPerDay = 15;
        /// <summary>Loyalty of a bonded dragon. It falls daily; feeding restores it. At zero the dragon goes wild again.</summary>
        public double LoyaltyMax = 100;
        public double LoyaltyDecayPerDay = 5;
        public double LoyaltyPerFeeding = 20;
    }

    public class TamingState
    {
        public double Trust;
        public bool Tamed;
        public string OwnerUid;
        public string OwnerName;
        public double SubduedUntilHours = -1;
        public double LastFedHours = -1e9;
        public double LastDecayDays = -1;
        public double Loyalty;
    }

    public enum FeedOutcome { NotReceptive, TooSoon, TrustGained, Bonded, LoyaltyRestored, NotOwner }

    public static class TamingRules
    {
        public static bool IsSubdued(TamingState s, double nowHours) => !s.Tamed && nowHours < s.SubduedUntilHours;

        /// <summary>True when the damage just taken should make a wild dragon yield.</summary>
        public static bool ShouldSubdue(TamingState s, double healthAfter, double maxHealth, TamingSettings cfg)
        {
            if (s.Tamed || maxHealth <= 0 || healthAfter <= 0) return false;
            return healthAfter / maxHealth <= cfg.SubdueHealthFraction;
        }

        public static void Subdue(TamingState s, double nowHours, TamingSettings cfg)
        {
            s.SubduedUntilHours = nowHours + cfg.SubdueHours;
        }

        /// <summary>A wild dragon accepts food only while subdued or once taming has begun.</summary>
        public static bool IsReceptive(TamingState s, double nowHours) => s.Tamed || IsSubdued(s, nowHours) || s.Trust > 0;

        public static FeedOutcome Feed(TamingState s, string playerUid, string playerName, double nowHours, TamingSettings cfg)
        {
            if (s.Tamed)
            {
                if (s.OwnerUid != playerUid) return FeedOutcome.NotOwner;
                if (nowHours - s.LastFedHours < cfg.FeedCooldownHours) return FeedOutcome.TooSoon;
                s.LastFedHours = nowHours;
                s.Loyalty = Math.Min(cfg.LoyaltyMax, s.Loyalty + cfg.LoyaltyPerFeeding);
                return FeedOutcome.LoyaltyRestored;
            }

            if (!IsReceptive(s, nowHours)) return FeedOutcome.NotReceptive;
            if (nowHours - s.LastFedHours < cfg.FeedCooldownHours) return FeedOutcome.TooSoon;

            s.LastFedHours = nowHours;
            s.Trust += cfg.TrustPerFeeding;
            // Every feeding keeps it calm a little longer, so a taming in progress isn't undone by the subdue timer running out.
            s.SubduedUntilHours = Math.Max(s.SubduedUntilHours, nowHours + cfg.SubdueHours);

            if (s.Trust >= cfg.TrustToTame)
            {
                s.Tamed = true;
                s.Trust = cfg.TrustToTame;
                s.OwnerUid = playerUid;
                s.OwnerName = playerName;
                s.Loyalty = cfg.LoyaltyMax;
                s.SubduedUntilHours = -1;
                return FeedOutcome.Bonded;
            }
            return FeedOutcome.TrustGained;
        }

        /// <summary>Applies daily decay. Returns true if a bonded dragon just went wild.</summary>
        public static bool Decay(TamingState s, double nowDays, TamingSettings cfg)
        {
            if (s.LastDecayDays < 0) { s.LastDecayDays = nowDays; return false; }
            double days = nowDays - s.LastDecayDays;
            if (days <= 0) return false;
            s.LastDecayDays = nowDays;

            if (s.Tamed)
            {
                s.Loyalty -= days * cfg.LoyaltyDecayPerDay;
                if (s.Loyalty <= 0)
                {
                    s.Tamed = false;
                    s.OwnerUid = null;
                    s.OwnerName = null;
                    s.Loyalty = 0;
                    s.Trust = 0;
                    return true;
                }
                return false;
            }

            if (s.Trust > 0) s.Trust = Math.Max(0, s.Trust - days * cfg.UntamedTrustDecayPerDay);
            return false;
        }
    }
}
