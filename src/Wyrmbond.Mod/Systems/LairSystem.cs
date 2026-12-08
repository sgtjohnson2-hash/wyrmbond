using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Wyrmbond.Core;
using Wyrmbond.Mod.Behaviors;

namespace Wyrmbond.Mod.Systems
{
    public class LairRecord
    {
        public long EntityId;
        public string DragonCode;
        public double X, Y, Z;
        public double ClaimedDays;
    }

    /// <summary>
    /// A wild hostile dragon that lands where no other lair is near claims that spot. It stops despawning, keeps to its
    /// territory and goes home after a chase. Lairs are saved with the world. Killing or taming the dragon clears the lair.
    /// No hoard or loot is created.
    /// </summary>
    public class LairSystem
    {
        const string SaveKey = "wyrmbond-lairs";
        readonly ICoreServerAPI sapi;
        readonly Func<WyrmbondConfig> cfg;
        public List<LairRecord> Lairs = new();

        public LairSystem(ICoreServerAPI sapi, Func<WyrmbondConfig> cfg)
        {
            this.sapi = sapi;
            this.cfg = cfg;
            sapi.Event.SaveGameLoaded += Load;
            sapi.Event.GameWorldSave += Save;
            sapi.Event.OnEntitySpawn += OnEntityAppears;
            sapi.Event.OnEntityLoaded += OnEntityAppears;
            sapi.Event.OnEntityDeath += OnEntityDeath;
            sapi.Event.OnEntityDespawn += (e, d) =>
            {
                if (d?.Reason is EnumDespawnReason.Unload or EnumDespawnReason.Death) return;
                var l = Lairs.FirstOrDefault(x => x.EntityId == e.EntityId);
                if (l == null) return;
                if (!e.Alive) { Lairs.Remove(l); Save(); }
                sapi.Logger.Warning("[wyrmbond] Lair dragon {0} ({1}) left the world ({2}) at {3:0} {4:0} {5:0}; {6}", e.Code, e.EntityId, d?.Reason, e.Pos.X, e.Pos.Y, e.Pos.Z,
                    e.Alive ? "its lair stays until it dies." : "it is gone and so is its lair.");
            };
            sapi.Event.RegisterGameTickListener(Tick, 2000, 500);
        }

        void Load()
        {
            try
            {
                var data = sapi.WorldManager.SaveGame.GetData(SaveKey);
                if (data != null) Lairs = JsonConvert.DeserializeObject<List<LairRecord>>(Encoding.UTF8.GetString(data)) ?? new();
            }
            catch (Exception e)
            {
                sapi.Logger.Error("[wyrmbond] Could not read lairs, starting fresh: {0}", e.Message);
                Lairs = new();
            }
            Publish();
        }

        /// <summary>Tree "wyrmbondLair" {x, y, z} (doubles) on the dragon, synced to clients.</summary>
        static void MarkLair(Entity e, LairRecord rec)
        {
            var lt = new Vintagestory.API.Datastructures.TreeAttribute();
            lt.SetDouble("x", rec.X); lt.SetDouble("y", rec.Y); lt.SetDouble("z", rec.Z);
            e.WatchedAttributes["wyrmbondLair"] = lt;
            e.WatchedAttributes.MarkPathDirty("wyrmbondLair");
        }

        /// <summary>
        /// Every lair, loaded or not, for other mods: sapi.ObjectCache["wyrmbond.lairs"] = List&lt;double[]&gt; {x, y, z, dragonEntityId}.
        /// </summary>
        public void Publish()
        {
            sapi.ObjectCache["wyrmbond.lairs"] = Lairs.Select(l => new[] { l.X, l.Y, l.Z, (double)l.EntityId }).ToList();
        }

        void Save() => sapi.WorldManager.SaveGame.StoreData(SaveKey, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(Lairs)));

        void OnEntityAppears(Entity e)
        {
            var c = cfg();
            if (!c.EnableLairs || !e.Alive) return;
            if (!Glob.MatchAny(c.TameableDragonCodes, e.Code.ToString())) return;
            var mount = e.GetBehavior<EntityBehaviorWyrmMount>();
            if (mount == null) return;

            var rec = Lairs.FirstOrDefault(l => l.EntityId == e.EntityId);
            if (rec != null) { MarkLair(e, rec); mount.MakePersistent(); return; }
            if (mount.Taming.Tamed || mount.Taming.Trust > 0) return;

            // Claim only on solid footing (Fantasy Creatures dragons can arrive mid-air).
            if (!e.OnGround && e.World.BlockAccessor.GetBlock(e.Pos.AsBlockPos.DownCopy()).Replaceable >= 6000) return;
            if (!LairRules.CanClaim(e.Pos.X, e.Pos.Z, Lairs.Select(l => (l.X, l.Z)), Lairs.Count, c.MaxLairs, c.MinLairSpacing)) return;

            rec = new LairRecord { EntityId = e.EntityId, DragonCode = e.Code.ToString(), X = e.Pos.X, Y = e.Pos.Y, Z = e.Pos.Z, ClaimedDays = e.World.Calendar.TotalDays };
            Lairs.Add(rec);
            MarkLair(e, rec);
            mount.MakePersistent();
            Publish();
            sapi.Logger.Notification("[wyrmbond] {0} ({1}) claimed a lair at {2:0} {3:0} {4:0}", e.Code, e.EntityId, rec.X, rec.Y, rec.Z);
        }

        void OnEntityDeath(Entity e, DamageSource source)
        {
            int n = Lairs.RemoveAll(l => l.EntityId == e.EntityId);
            if (n > 0) Publish();
            if (n > 0) sapi.Logger.Notification("[wyrmbond] Lair of {0} ({1}) is empty: the dragon died", e.Code, e.EntityId);
        }

        /// <summary>Called when the lair dragon is bonded to a player.</summary>
        public void Release(Entity e)
        {
            if (Lairs.RemoveAll(l => l.EntityId == e.EntityId) > 0)
            {
                Publish();
                e.WatchedAttributes.RemoveAttribute("wyrmbondLair");
                sapi.Logger.Notification("[wyrmbond] Lair of {0} ({1}) released: the dragon was bonded", e.Code, e.EntityId);
            }
        }

        public LairRecord Nearest(double x, double z, long? exceptId)
        {
            LairRecord best = null; double bestD = double.MaxValue;
            foreach (var l in Lairs)
            {
                if (exceptId.HasValue && l.EntityId == exceptId.Value) continue;
                double d = (l.X - x) * (l.X - x) + (l.Z - z) * (l.Z - z);
                if (d < bestD) { bestD = d; best = l; }
            }
            return best;
        }

        void Tick(float dt)
        {
            var c = cfg();
            if (!c.EnableLairs) return;
            foreach (var l in Lairs)
            {
                var e = sapi.World.GetEntityById(l.EntityId);
                if (e == null || !e.Alive) continue;
                double dx = e.Pos.X - l.X, dz = e.Pos.Z - l.Z;
                if (dx * dx + dz * dz < c.LairLeash * c.LairLeash) continue;
                if (TaskTargets.InCombat(e)) continue;
                var dir = e.GetBehavior<EntityBehaviorDirected>();
                if (dir != null && dir.Active && dir.Reason == "hunt" && dx * dx + dz * dz < c.Dragons.HuntRange * c.Dragons.HuntRange * 1.5) continue; // out hunting
                e.GetBehavior<EntityBehaviorDirected>()?.MoveTo(new Vec3d(l.X, l.Y, l.Z), (float)c.LairHomeSpeed, 3, 20, vetoAttack: false, reason: "home");
            }
        }
    }
}
