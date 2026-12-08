using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Wyrmbond.Core;

namespace Wyrmbond.Mod.Behaviors
{
    /// <summary>
    /// Bill's rule: a dragon that a group attacks and fails to kill follows them home and tries to destroy where they came from.
    /// A "group" is two or more attackers of the same side (one ork clan, the Holy Order, or players) within a minute. Once
    /// the fight has been quiet for 20 s and the dragon lives, it follows the nearest attacker for up to 3 minutes, then flies
    /// to their home (the clan's camp, the nearest Order land, the players' land claim or bed) and razes it: wood is set on
    /// fire with real fire blocks that burn and spread the vanilla way, other built blocks are broken (contents spill).
    /// Bounded: one act every few seconds, at most RazeBlocks acts and RazeMinutes per vendetta, scaled by the load governor.
    /// It breaks off when badly hurt. Overrides the sparing rules for that side until it ends.
    /// Other mods see it on the dragon as WatchedAttributes tree "wyrmbondVendetta" {group, x, y, z, phase, until} and in
    /// sapi.ObjectCache["wyrmbond.vendettas"] as List&lt;double[]&gt; {x, z, dragonEntityId, phase (1 follow, 2 travel, 3 raze), side (1 Order, 2 clan, 3 players)}.
    /// </summary>
    public partial class EntityBehaviorDragonMind
    {
        public const string VendettaKey = "wyrmbondVendetta";
        readonly Dictionary<string, (string group, double ms)> recentAttackers = new();
        double lastGroupHitMs;
        Vec3d vendettaHome;
        string vendettaGroup;
        int vendettaPhase, vendettaActs;
        double vendettaStartMs, vendettaPhaseMs, nextActMs;
        long followId;

        static string GroupOf(Entity attacker)
        {
            int clan = attacker.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey);
            if (clan > 0) return "clan:" + clan;
            if (attacker.Code.Domain == "holyorder") return "order";
            if (attacker is EntityPlayer) return "players";
            return null;
        }

        void NoteAttacker(Entity attacker)
        {
            string g = GroupOf(attacker);
            if (g == null) return;
            double now = entity.World.ElapsedMilliseconds;
            recentAttackers[KeyOf(attacker)] = (g, now);
            lastGroupHitMs = now;
        }

        public bool InVendettaWith(Entity e) => vendettaGroup != null && GroupOf(e) == vendettaGroup;

        void TickVendetta()
        {
            if (!D.Vendettas || Bonded) return;
            double now = entity.World.ElapsedMilliseconds;
            if (vendettaGroup == null)
            {
                foreach (var k in recentAttackers.Where(kv => now - kv.Value.ms > 60000).Select(kv => kv.Key).ToList()) recentAttackers.Remove(k);
                if (recentAttackers.Count < 2 || now - lastGroupHitMs < 20000) return;
                var group = recentAttackers.Values.GroupBy(v => v.group).OrderByDescending(g => g.Count()).First();
                if (group.Count() < 2) return;
                var attackers = recentAttackers.Where(kv => kv.Value.group == group.Key).Select(kv => kv.Key).ToList();
                recentAttackers.Clear();
                var home = HomeOf(group.Key, attackers);
                if (home == null) { sapi.Logger.Notification("[wyrmbond] {0} was attacked by {1} but can't tell where they live", Name, group.Key); return; }
                StartVendetta(group.Key, home, attackers);
                return;
            }

            var hp = entity.GetBehavior<EntityBehaviorHealth>();
            if (hp != null && hp.Health < hp.MaxHealth * D.VendettaFleeHealth) { EndVendetta("too badly hurt"); return; }
            if (now - vendettaStartMs > (D.VendettaFollowMinutes + D.VendettaTravelMinutes + D.RazeMinutes) * 60000) { EndVendetta("ran out of time"); return; }
            var dir = entity.GetBehavior<EntityBehaviorDirected>();
            switch (vendettaPhase)
            {
                case 1:
                {
                    var prey = followId != 0 ? entity.World.GetEntityById(followId) : null;
                    if (prey == null || !prey.Alive || now - vendettaPhaseMs > D.VendettaFollowMinutes * 60000 || prey.Pos.HorDistanceTo(vendettaHome) < D.RazeRadius)
                    { SetPhase(2); return; }
                    if (prey.Pos.DistanceTo(entity.Pos) > 16) dir?.MoveTo(prey.Pos.XYZ, 0.045f, 10, 6, vetoAttack: false, reason: "vendetta", pathfind: false);
                    return;
                }
                case 2:
                {
                    double d = entity.Pos.XYZ.HorizontalSquareDistanceTo(vendettaHome);
                    if (d < D.RazeRadius * D.RazeRadius) { SetPhase(3); return; }
                    if (now - vendettaPhaseMs > D.VendettaTravelMinutes * 60000) { EndVendetta("never got there"); return; }
                    dir?.MoveTo(vendettaHome, 0.05f, 6, 6, vetoAttack: false, reason: "vendetta", pathfind: false);
                    if (dir == null || !dir.Active || dir.Failed) { unstickTo = vendettaHome.AddCopy(0, 6, 0); unstickUntilMs = now + 6000; }
                    return;
                }
                case 3:
                {
                    if (vendettaActs >= D.RazeBlocks) { EndVendetta("its fury is spent"); return; }
                    double factor = WyrmbondSystem.Instance?.Governor?.Factor ?? 1;
                    if (now < nextActMs) return;
                    nextActMs = now + D.RazeSecondsPerAct * 1000 / Math.Max(0.2, factor);
                    if (entity.Pos.XYZ.HorizontalSquareDistanceTo(vendettaHome) > D.RazeRadius * D.RazeRadius * 2.25)
                        dir?.MoveTo(vendettaHome, 0.05f, 4, 6, vetoAttack: false, reason: "vendetta", pathfind: false);
                    RazeOne();
                    return;
                }
            }
        }

        Vec3d HomeOf(string group, List<string> attackerKeys)
        {
            var here = entity.Pos.XYZ;
            if (group.StartsWith("clan:"))
            {
                var clan = WyrmbondSystem.Instance?.Clans?.Get(int.Parse(group.Substring(5)));
                return clan == null ? null : new Vec3d(clan.X, clan.Y, clan.Z);
            }
            if (group == "order")
            {
                if (!sapi.ObjectCache.TryGetValue("holyorder.territories", out var t) || t is not List<double[]> lands || lands.Count == 0) return null;
                var near = lands.OrderBy(l => (l[0] - here.X) * (l[0] - here.X) + (l[1] - here.Z) * (l[1] - here.Z)).First();
                return new Vec3d(near[0], sapi.World.BlockAccessor.GetRainMapHeightAt((int)near[0], (int)near[1]), near[1]);
            }
            // Players: the land claim one of them owns nearest the fight, else a bed they've set as their spawn.
            Vec3d best = null; double bestD = double.MaxValue;
            foreach (var uid in attackerKeys)
            {
                foreach (var c in sapi.WorldManager.LandClaims.Where(c => c.OwnedByPlayerUid == uid))
                    foreach (var a in c.Areas)
                    {
                        var center = new Vec3d((a.X1 + a.X2) / 2.0, (a.Y1 + a.Y2) / 2.0, (a.Z1 + a.Z2) / 2.0);
                        double dd = center.SquareDistanceTo(here);
                        if (dd < bestD) { bestD = dd; best = center; }
                    }
                if (best == null && sapi.World.PlayerByUid(uid) is IServerPlayer sp)
                {
                    var spawn = sp.GetSpawnPosition(false);
                    var def = sapi.World.DefaultSpawnPosition;
                    if (spawn != null && def != null && (Math.Abs(spawn.X - def.X) > 8 || Math.Abs(spawn.Z - def.Z) > 8)) best = new Vec3d(spawn.X, spawn.Y, spawn.Z);
                }
            }
            return best;
        }

        void StartVendetta(string group, Vec3d home, List<string> attackers)
        {
            vendettaGroup = group; vendettaHome = home; vendettaActs = 0;
            vendettaStartMs = entity.World.ElapsedMilliseconds;
            followId = 0;
            foreach (var k in attackers)
            {
                Entity e = k.StartsWith("e:") && long.TryParse(k.Substring(2), out long id) ? entity.World.GetEntityById(id) : sapi.World.PlayerByUid(k)?.Entity;
                if (e != null && e.Alive) { followId = e.EntityId; break; }
            }
            SetPhase(followId != 0 ? 1 : 2);
            sapi.Logger.Notification("[wyrmbond] {0} swears vengeance on {1}: it was attacked by {2} of them and lives. Their home: {3:0} {4:0} {5:0}", Name, group, attackers.Count, home.X, home.Y, home.Z);
            foreach (var p in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
                if (p.Entity != null && p.Entity.Pos.DistanceTo(entity.Pos) < D.SpeechRange * 2)
                    SayTo(p, "vendetta", Attitude.Grudge, force: true);
        }

        void SetPhase(int phase)
        {
            vendettaPhase = phase;
            vendettaPhaseMs = entity.World.ElapsedMilliseconds;
            var t = new TreeAttribute();
            t.SetString("group", vendettaGroup);
            t.SetDouble("x", vendettaHome.X); t.SetDouble("y", vendettaHome.Y); t.SetDouble("z", vendettaHome.Z);
            t.SetString("phase", phase switch { 1 => "follow", 2 => "travel", _ => "raze" });
            entity.WatchedAttributes[VendettaKey] = t;
            entity.WatchedAttributes.MarkPathDirty(VendettaKey);
            Publish();
            if (phase == 3) sapi.Logger.Notification("[wyrmbond] {0} has reached the home of {1} at {2:0} {3:0} and starts to burn it", Name, vendettaGroup, vendettaHome.X, vendettaHome.Z);
        }

        void EndVendetta(string why)
        {
            sapi.Logger.Notification("[wyrmbond] {0} ends its vengeance on {1}: {2} ({3} blocks burned or broken)", Name, vendettaGroup, why, vendettaActs);
            vendettaGroup = null; vendettaHome = null; vendettaPhase = 0; followId = 0;
            entity.WatchedAttributes.RemoveAttribute(VendettaKey);
            Publish();
        }

        void Publish()
        {
            if (!sapi.ObjectCache.TryGetValue("wyrmbond.vendettas", out var o) || o is not List<double[]> list) sapi.ObjectCache["wyrmbond.vendettas"] = list = new List<double[]>();
            list.RemoveAll(v => (long)v[2] == entity.EntityId);
            if (vendettaGroup != null)
                list.Add(new[] { vendettaHome.X, vendettaHome.Z, entity.EntityId, vendettaPhase, vendettaGroup == "order" ? 1 : vendettaGroup.StartsWith("clan:") ? 2 : 3 });
        }

        /// <summary>One act of destruction near the home: wood is set alight with a real fire block, other built blocks are broken.</summary>
        void RazeOne()
        {
            var ba = sapi.World.BlockAccessor;
            var rand = entity.World.Rand;
            int r = (int)D.RazeRadius;
            for (int tries = 0; tries < 24; tries++)
            {
                int x = (int)vendettaHome.X + rand.Next(-r, r + 1), z = (int)vendettaHome.Z + rand.Next(-r, r + 1);
                int top = ba.GetRainMapHeightAt(x, z);
                var pos = new BlockPos(x, top, z, entity.Pos.Dimension);
                var b = ba.GetBlock(pos);
                if (b.Id == 0 || b.IsLiquid() || !IsBuilt(b)) continue;
                vendettaActs++;
                if (b.CombustibleProps != null || b.BlockMaterial is EnumBlockMaterial.Wood or EnumBlockMaterial.Leaves or EnumBlockMaterial.Cloth)
                {
                    var fire = entity.World.GetBlock(new AssetLocation("fire"));
                    var air = pos.UpCopy();
                    if (fire != null && ba.GetBlock(air).Replaceable >= 6000)
                    {
                        ba.SetBlock(fire.BlockId, air);
                        ba.GetBlockEntity(air)?.GetBehavior<BEBehaviorBurning>()?.OnFirePlaced(air, pos, null);
                        sapi.Logger.Audit("[wyrmbond] Dragon {0} set fire to {1} at {2} (vendetta on {3})", Name, b.Code, pos, vendettaGroup);
                        return;
                    }
                }
                sapi.Logger.Audit("[wyrmbond] Dragon {0} broke {1} at {2} (vendetta on {3})", Name, b.Code, pos, vendettaGroup);
                ba.BreakBlock(pos, null);
                return;
            }
        }

        /// <summary>Blocks that look made, not grown: planks, logs set as walls, bricks, cobble, glass, doors, chests, roofing and the like.</summary>
        static bool IsBuilt(Block b)
        {
            string p = b.Code.Path;
            if (b.BlockMaterial is EnumBlockMaterial.Brick or EnumBlockMaterial.Glass or EnumBlockMaterial.Ceramic or EnumBlockMaterial.Cloth) return true;
            string[] made = { "plank", "brick", "cobble", "door", "fence", "chest", "roof", "thatch", "wall", "stair", "slab", "bed-", "palisade", "barrel", "log-placed", "debarkedlog", "stonepath", "window", "table", "shelf", "rack", "storage", "fire" };
            return made.Any(m => p.Contains(m)) || p.StartsWith("log-") && !p.Contains("grown");
        }
    }
}
