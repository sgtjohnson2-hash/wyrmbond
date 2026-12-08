using System;

namespace Wyrmbond.Core
{
    /// <summary>What one ork clan thinks of the Holy Order, and why. Saved with the clan.</summary>
    public class OrderTies
    {
        public bool Met;
        public double MetDays = -1;
        /// <summary>-100 (blood enemies) .. 100 (trusted trading partner). Orks start wary.</summary>
        public double Standing;
        /// <summary>Orks the Order has killed that the clan hasn't paid back yet.</summary>
        public int BloodDebt;
        public int OrksKilledByOrder, OrderKilledByOrks;
        public bool Feud;
        public double FeudSinceDays = -1;
        public int Trades, Refused, EnvoysAttacked, Ignored;
        public double LastEnvoyDays = -100, LastBattleDays = -100;
        public int Battles, BattlesWon, BattlesLost;
        /// <summary>The last stance the Order declared to this clan ("truce", "war", "" if none).</summary>
        public string OrderStance = "";
        public string LastReason = "";
    }

    public class OrderRelationSettings
    {
        public bool Enabled = true;
        public double StartStanding = -20;
        /// <summary>Standing drifts back to this a little each day: grudges fade, friendships cool.</summary>
        public double RestingStanding = -20;
        public double DriftPerDay = 1.5;
        public double PerOrkKilled = -8, PerOrderKilled = -2;
        public double TradeAccepted = 12, TradeRefused = -6, EnvoyAttacked = -30, EnvoyIgnored = -2;
        public double TruceDeclared = 15, WarDeclared = -35;
        public double FeudAt = -50;
        public int FeudAtBloodDebt = 3;
        public double PeaceAbove = -35;
        /// <summary>Orks attack Order men on sight (outside a raid) at or below this standing.</summary>
        public double HostileAt = -40;
        public double EnvoyEveryDays = 3;
        public double TradeAbove = -45;
        public int SurplusToTrade = 8;
        public int BattleMinWarriors = 10;
        public double BattleEveryDays = 4;
        public double MusterMinutes = 3, AdvanceMinutes = 6, BattleMinutes = 8;
        public double RoutAtLosses = 0.5;
        public double ContactRange = 24;
        public double EnvoyWaitMinutes = 3;
    }

    public enum OrderIntent { None, Envoy, Raid, Battle }

    /// <summary>Engine-free rules for ork clans and the Holy Order.</summary>
    public static class OrderRelations
    {
        static double Clamp(double v) => Math.Max(-100, Math.Min(100, v));

        public static bool Contact(OrderTies t, double nowDays, OrderRelationSettings s)
        {
            if (t.Met) return false;
            t.Met = true; t.MetDays = nowDays; t.Standing = s.StartStanding; t.LastReason = "first met";
            return true;
        }

        public static void Shift(OrderTies t, double delta, string why, double nowDays, OrderRelationSettings s)
        {
            if (!t.Met) Contact(t, nowDays, s);
            t.Standing = Clamp(t.Standing + delta);
            t.LastReason = why;
            UpdateFeud(t, nowDays, s);
        }

        public static void OrkKilledByOrder(OrderTies t, double nowDays, OrderRelationSettings s)
        {
            t.OrksKilledByOrder++; t.BloodDebt++;
            Shift(t, s.PerOrkKilled, "the Order killed one of ours", nowDays, s);
        }

        /// <summary>An Order man killed by the clan. During a feud it pays back blood owed.</summary>
        public static void OrderKilledByOrk(OrderTies t, double nowDays, OrderRelationSettings s)
        {
            t.OrderKilledByOrks++;
            if (t.BloodDebt > 0) t.BloodDebt--;
            Shift(t, s.PerOrderKilled, "we killed one of theirs", nowDays, s);
        }

        public static void EnvoyAnswered(OrderTies t, string answer, double nowDays, OrderRelationSettings s)
        {
            switch (answer)
            {
                case "accept": t.Trades++; Shift(t, s.TradeAccepted, "they traded with us", nowDays, s); break;
                case "refuse": t.Refused++; Shift(t, s.TradeRefused, "they turned our envoy away", nowDays, s); break;
                case "attack": t.EnvoysAttacked++; t.BloodDebt++; Shift(t, s.EnvoyAttacked, "they attacked our envoy", nowDays, s); break;
                default: t.Ignored++; Shift(t, s.EnvoyIgnored, "nobody came to meet our envoy", nowDays, s); break;
            }
        }

        public static void OrderDeclares(OrderTies t, string stance, double nowDays, OrderRelationSettings s)
        {
            t.OrderStance = stance ?? "";
            if (stance == "truce")
            {
                // A truce only takes if little blood is owed: orks don't forgive a fresh debt.
                if (t.BloodDebt <= 1) { t.BloodDebt = 0; Shift(t, s.TruceDeclared, "the Order offered a truce", nowDays, s); }
                else Shift(t, s.TruceDeclared / 3, "the Order offered a truce while it owes blood", nowDays, s);
            }
            else if (stance == "war") Shift(t, s.WarDeclared, "the Order declared war", nowDays, s);
        }

        public static void UpdateFeud(OrderTies t, double nowDays, OrderRelationSettings s)
        {
            if (!t.Feud && (t.Standing <= s.FeudAt || t.BloodDebt >= s.FeudAtBloodDebt || t.OrderStance == "war"))
            { t.Feud = true; t.FeudSinceDays = nowDays; }
            else if (t.Feud && t.Standing > s.PeaceAbove && t.BloodDebt == 0 && t.OrderStance != "war")
            { t.Feud = false; t.FeudSinceDays = -1; }
        }

        /// <summary>Daily: standing drifts toward rest; bloodlust (0..100) pulls it down a little.</summary>
        public static void Day(OrderTies t, double days, double bloodlust, double nowDays, OrderRelationSettings s)
        {
            if (!t.Met) return;
            double target = s.RestingStanding - bloodlust / 10;
            double step = s.DriftPerDay * days;
            if (t.Standing > target) t.Standing = Math.Max(target, t.Standing - step);
            else if (t.Standing < target && t.BloodDebt == 0) t.Standing = Math.Min(target, t.Standing + step);
            UpdateFeud(t, nowDays, s);
        }

        public static bool Hostile(OrderTies t, OrderRelationSettings s) => t.Feud || t.Standing <= s.HostileAt || t.OrderStance == "war";

        /// <summary>What the clan wants to do about the Order today.</summary>
        public static OrderIntent Decide(OrderTies t, int warriors, bool hasSurplus, double nowDays, double roll, OrderRelationSettings s)
        {
            if (!s.Enabled || !t.Met) return OrderIntent.None;
            if (t.Feud)
            {
                if (warriors >= s.BattleMinWarriors && nowDays - t.LastBattleDays >= s.BattleEveryDays) return OrderIntent.Battle;
                return roll < 0.5 ? OrderIntent.Raid : OrderIntent.None;
            }
            if (hasSurplus && t.Standing > s.TradeAbove && nowDays - t.LastEnvoyDays >= s.EnvoyEveryDays) return OrderIntent.Envoy;
            return OrderIntent.None;
        }

        public static string Describe(OrderTies t)
        {
            if (!t.Met) return "has not met the Order";
            return $"Order standing {t.Standing:0}{(t.Feud ? " FEUD" : "")}, blood owed {t.BloodDebt}, trades {t.Trades}/refused {t.Refused}/envoys attacked {t.EnvoysAttacked}, battles {t.Battles} (won {t.BattlesWon}, lost {t.BattlesLost}), kills {t.OrderKilledByOrks}:{t.OrksKilledByOrder}{(t.OrderStance != "" ? ", Order says " + t.OrderStance : "")} ({t.LastReason})";
        }
    }
}
