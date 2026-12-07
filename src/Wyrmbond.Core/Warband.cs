using System;
using System.Collections.Generic;
using System.Linq;

namespace Wyrmbond.Core
{
    public class WarbandSettings
    {
        /// <summary>Members closer than this (blocks) to any other member belong to the same warband.</summary>
        public double LinkRange = 24;
        /// <summary>Idle members farther than this from their leader walk back to him.</summary>
        public double RallyDistance = 10;
        /// <summary>Members within this range of a fighting comrade join the fight against the same foe.</summary>
        public double CallToArmsRange = 28;
        /// <summary>Goblins hold back until an ork is within this range of the target.</summary>
        public double GoblinWaitForOrkRange = 8;
        /// <summary>The band routs when it has lost this fraction of the members it entered the fight with, or its leader.</summary>
        public double RoutLossFraction = 0.5;
        public double RoutSeconds = 30;
        /// <summary>Bands smaller than this get no tactics (a lone ork is just an ork).</summary>
        public int MinBandSize = 2;
    }

    public class Fighter
    {
        public long Id;
        public double X, Y, Z;
        public double MaxHealth;
        public bool IsGoblin;
        /// <summary>Entity id of the current combat target, 0 if none.</summary>
        public long TargetId;
        public double TargetX, TargetY, TargetZ;
    }

    public class Band
    {
        public List<Fighter> Members = new List<Fighter>();
        public Fighter Leader;
        public long Key => Leader?.Id ?? 0;
    }

    public enum OrderKind { None, Rally, JoinFight, HoldBack, Rout }

    public struct WarbandOrder
    {
        public long FighterId;
        public OrderKind Kind;
        public long TargetId;
        public double X, Y, Z;
    }

    /// <summary>Per-band memory between ticks (fight size, leader) for morale.</summary>
    public class BandMemory
    {
        public int SizeAtEngage;
        public long LeaderAtEngage;
        public bool Engaged;
        public double RoutUntil;
        public double LastSeen;
    }

    public static class WarbandRules
    {
        static double Dist(Fighter a, Fighter b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        public static List<Band> Group(IList<Fighter> fighters, WarbandSettings cfg)
        {
            int n = fighters.Count;
            var parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;
            int Find(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }

            double r2 = cfg.LinkRange * cfg.LinkRange;
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                {
                    double dx = fighters[i].X - fighters[j].X, dy = fighters[i].Y - fighters[j].Y, dz = fighters[i].Z - fighters[j].Z;
                    if (dx * dx + dy * dy + dz * dz <= r2) parent[Find(i)] = Find(j);
                }

            var bands = new Dictionary<int, Band>();
            for (int i = 0; i < n; i++)
            {
                int root = Find(i);
                if (!bands.TryGetValue(root, out var b)) bands[root] = b = new Band();
                b.Members.Add(fighters[i]);
            }
            foreach (var b in bands.Values) b.Leader = PickLeader(b.Members);
            return bands.Values.ToList();
        }

        /// <summary>Orks lead before goblins; then the toughest; ties go to the oldest (lowest id).</summary>
        public static Fighter PickLeader(IList<Fighter> members) =>
            members.OrderBy(m => m.IsGoblin ? 1 : 0).ThenByDescending(m => m.MaxHealth).ThenBy(m => m.Id).FirstOrDefault();

        /// <summary>
        /// Decides orders for one band. nowSeconds is server time; memory persists per band between calls.
        /// The rules only move and target, they never touch health, damage or items.
        /// </summary>
        public static List<WarbandOrder> Decide(Band band, BandMemory mem, double nowSeconds, WarbandSettings cfg)
        {
            var orders = new List<WarbandOrder>();
            mem.LastSeen = nowSeconds;
            if (band.Members.Count < cfg.MinBandSize && !mem.Engaged) return orders;

            var fighting = band.Members.Where(m => m.TargetId != 0).ToList();

            // Morale
            if (nowSeconds < mem.RoutUntil)
            {
                var threat = fighting.FirstOrDefault();
                foreach (var m in band.Members)
                    orders.Add(new WarbandOrder { FighterId = m.Id, Kind = OrderKind.Rout, X = threat?.TargetX ?? m.X, Y = threat?.TargetY ?? m.Y, Z = threat?.TargetZ ?? m.Z });
                return orders;
            }

            if (fighting.Count > 0 && !mem.Engaged)
            {
                mem.Engaged = true;
                mem.SizeAtEngage = band.Members.Count;
                mem.LeaderAtEngage = band.Leader?.Id ?? 0;
            }
            else if (fighting.Count == 0 && mem.Engaged)
            {
                mem.Engaged = false;
            }

            if (mem.Engaged)
            {
                bool leaderLost = mem.LeaderAtEngage != 0 && !band.Members.Any(m => m.Id == mem.LeaderAtEngage);
                double lost = mem.SizeAtEngage <= 0 ? 0 : 1.0 - (double)band.Members.Count / mem.SizeAtEngage;
                if ((leaderLost && mem.SizeAtEngage >= cfg.MinBandSize) || lost >= cfg.RoutLossFraction)
                {
                    mem.RoutUntil = nowSeconds + cfg.RoutSeconds;
                    mem.Engaged = false;
                    var threat = fighting.FirstOrDefault();
                    foreach (var m in band.Members)
                        orders.Add(new WarbandOrder { FighterId = m.Id, Kind = OrderKind.Rout, X = threat?.TargetX ?? m.X, Y = threat?.TargetY ?? m.Y, Z = threat?.TargetZ ?? m.Z });
                    return orders;
                }
            }

            if (fighting.Count > 0)
            {
                // The foe most of the band is already on.
                var focus = fighting.GroupBy(f => f.TargetId).OrderByDescending(g => g.Count()).First().First();
                bool orkNearFoe = band.Members.Any(m => !m.IsGoblin && m.TargetId == focus.TargetId &&
                    Math.Sqrt(Sq(m.X - focus.TargetX) + Sq(m.Y - focus.TargetY) + Sq(m.Z - focus.TargetZ)) <= cfg.GoblinWaitForOrkRange);
                bool anyOrk = band.Members.Any(m => !m.IsGoblin);

                foreach (var m in band.Members)
                {
                    if (m.IsGoblin && anyOrk && !orkNearFoe)
                    {
                        orders.Add(new WarbandOrder { FighterId = m.Id, Kind = OrderKind.HoldBack, TargetId = focus.TargetId, X = focus.TargetX, Y = focus.TargetY, Z = focus.TargetZ });
                        continue;
                    }
                    if (m.TargetId != 0) continue;
                    if (Dist(m, focus) > cfg.CallToArmsRange) continue;
                    orders.Add(new WarbandOrder { FighterId = m.Id, Kind = OrderKind.JoinFight, TargetId = focus.TargetId, X = focus.TargetX, Y = focus.TargetY, Z = focus.TargetZ });
                }
                return orders;
            }

            // At rest: stay together around the leader.
            var leader = band.Leader;
            if (leader == null) return orders;
            foreach (var m in band.Members)
            {
                if (m == leader) continue;
                if (Dist(m, leader) > cfg.RallyDistance)
                    orders.Add(new WarbandOrder { FighterId = m.Id, Kind = OrderKind.Rally, X = leader.X, Y = leader.Y, Z = leader.Z });
            }
            return orders;
        }

        static double Sq(double v) => v * v;
    }
}
