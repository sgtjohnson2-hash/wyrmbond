using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Wyrmbond.Core;
using Wyrmbond.Mod.Behaviors;

namespace Wyrmbond.Mod.Systems
{
    /// <summary>
    /// Groups nearby orks and goblins into warbands and gives them tactics: stay with the leader, join a comrade's fight,
    /// goblins wait for the orks to close first, and rout when the band loses half its number or its leader.
    /// Purely movement and targeting; no stats, items or spawns.
    /// </summary>
    public class WarbandDirector
    {
        readonly ICoreServerAPI sapi;
        readonly Func<WyrmbondConfig> cfg;
        readonly HashSet<long> tracked = new();
        readonly Dictionary<long, BandMemory> memory = new();
        // Which band key each fighter belonged to last tick, so memory follows a band when its leader changes.
        readonly Dictionary<long, long> lastBandOf = new();
        List<Band> lastBands = new();

        public WarbandDirector(ICoreServerAPI sapi, Func<WyrmbondConfig> cfg)
        {
            this.sapi = sapi;
            this.cfg = cfg;
            sapi.Event.OnEntitySpawn += Track;
            sapi.Event.OnEntityLoaded += Track;
            sapi.Event.OnEntityDespawn += (e, d) => tracked.Remove(e.EntityId);
            sapi.Event.OnEntityDeath += (e, d) => tracked.Remove(e.EntityId);
            sapi.Event.RegisterGameTickListener(Tick, (int)(cfg().WarbandTickSeconds * 1000), 700);
        }

        bool IsOrk(Entity e) => Glob.MatchAny(cfg().OrkCodes, e.Code.ToString());
        bool IsGoblin(Entity e) => Glob.MatchAny(cfg().GoblinCodes, e.Code.ToString());

        void Track(Entity e)
        {
            if (!cfg().EnableWarbands || (cfg().MaxTrackedFighters > 0 && tracked.Count >= cfg().MaxTrackedFighters)) return;
            if (IsOrk(e) || IsGoblin(e)) tracked.Add(e.EntityId);
        }

        public int TrackedCount => tracked.Count;
        public IEnumerable<long> Tracked => tracked;
        public IReadOnlyList<Band> Bands => lastBands;

        public (Vec3d pos, int size)? NearestBand(Vec3d from)
        {
            Band best = null; double bestD = double.MaxValue;
            foreach (var b in lastBands)
            {
                if (b.Leader == null || b.Members.Count < 2) continue;
                double d = from.SquareDistanceTo(b.Leader.X, b.Leader.Y, b.Leader.Z);
                if (d < bestD) { bestD = d; best = b; }
            }
            return best == null ? null : (new Vec3d(best.Leader.X, best.Leader.Y, best.Leader.Z), best.Members.Count);
        }

        void Tick(float dt)
        {
            var c = cfg();
            if (!c.EnableWarbands || tracked.Count == 0) { lastBands = new(); return; }
            // Under heavy load, skip some director ticks; the creatures' own AI keeps running.
            var gov = WyrmbondSystem.Instance?.Governor;
            if (gov != null && gov.Factor < 0.3 && sapi.World.Rand.NextDouble() > gov.Factor * 3) return;

            var fighters = new List<Fighter>();
            var entities = new Dictionary<long, Entity>();
            foreach (var id in tracked.ToArray())
            {
                var e = sapi.World.GetEntityById(id);
                if (e == null || !e.Alive || e.State != EnumEntityState.Active) { if (e == null || !e.Alive) tracked.Remove(id); continue; }
                if (c.EnableOrkClans && OrkClanSystem.IsClansman(e)) continue; // clans run their own war
                entities[id] = e;
                var target = TaskTargets.ActiveTarget(e);
                fighters.Add(new Fighter
                {
                    Id = id, X = e.Pos.X, Y = e.Pos.Y, Z = e.Pos.Z,
                    MaxHealth = e.GetBehavior<Vintagestory.GameContent.EntityBehaviorHealth>()?.MaxHealth ?? 1,
                    IsGoblin = IsGoblin(e),
                    TargetId = target?.EntityId ?? 0,
                    TargetX = target?.Pos.X ?? 0, TargetY = target?.Pos.Y ?? 0, TargetZ = target?.Pos.Z ?? 0,
                });
            }

            var bands = WarbandRules.Group(fighters, c.Warband);
            double now = sapi.World.ElapsedMilliseconds / 1000.0;

            foreach (var band in bands)
            {
                // Find this band's memory: the key most of its members had last tick.
                long key = band.Members.Select(m => lastBandOf.TryGetValue(m.Id, out var k) ? k : 0).Where(k => k != 0)
                    .GroupBy(k => k).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
                if (key == 0) key = band.Key;
                if (!memory.TryGetValue(key, out var mem)) memory[key] = mem = new BandMemory();
                foreach (var m in band.Members) lastBandOf[m.Id] = key;

                foreach (var order in WarbandRules.Decide(band, mem, now, c.Warband))
                {
                    if (!entities.TryGetValue(order.FighterId, out var e)) continue;
                    var dir = e.GetBehavior<EntityBehaviorDirected>();
                    switch (order.Kind)
                    {
                        case OrderKind.Rally:
                            dir?.MoveTo(new Vec3d(order.X, order.Y, order.Z), (float)c.RallySpeed, (float)(c.Warband.RallyDistance * 0.5), 8, vetoAttack: false, reason: "rally");
                            break;
                        case OrderKind.JoinFight:
                            var foe = sapi.World.GetEntityById(order.TargetId);
                            if (foe != null && foe.Alive) { dir?.Clear(); TaskTargets.Alert(e, foe); }
                            break;
                        case OrderKind.HoldBack:
                            dir?.HoldBack(c.WarbandTickSeconds + 0.5);
                            break;
                        case OrderKind.Rout:
                            dir?.Flee(new Vec3d(order.X, order.Y, order.Z), (float)c.RoutSpeed, 30, Math.Min(c.Warband.RoutSeconds, 15));
                            break;
                    }
                }
            }

            // Forget memories of bands not seen for a while, and dead fighters.
            foreach (var k in memory.Where(kv => now - kv.Value.LastSeen > 120).Select(kv => kv.Key).ToList()) memory.Remove(k);
            foreach (var id in lastBandOf.Keys.Where(id => !tracked.Contains(id)).ToList()) lastBandOf.Remove(id);
            lastBands = bands;
        }
    }
}
