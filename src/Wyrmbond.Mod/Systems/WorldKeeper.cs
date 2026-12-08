using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace Wyrmbond.Mod.Systems
{
    /// <summary>
    /// Keeps ork clans and dragon lairs living while no player is near (Bill: the world should live without players).
    /// Vintage Story only keeps chunks loaded near players and only runs a creature's AI and physics while a player is
    /// within its simulation range. So, like the Holy Order (0.8.17+):
    /// 1. chunk columns around every clan camp (wide enough for its mine and forge yard), every bodied clansman and every
    ///    lair are force-loaded; columns nobody of ours needed for 5 real minutes are let go, unless a player is near;
    /// 2. the clansmen, lair dragons and every creature near them are kept Active and physics-tracked (a Harmony patch
    ///    on Entity.AlwaysActive and PhysicsManager.UpdateTrackedEntityState, the same two spots the Holy Order patches).
    /// Harmony is reached by reflection (the game ships it), so there is no build dependency.
    /// Nothing is given or skipped: the creatures just keep being simulated as if a player stood there.
    /// All of it runs inside the shared load governor: under load the refresh slows down.
    /// </summary>
    public class WorldKeeper
    {
        const string SaveKey = "wyrmbond-forced";
        readonly ICoreServerAPI sapi;
        readonly Func<WyrmbondConfig> cfg;
        readonly Dictionary<long, double> forced = new();
        /// <summary>Where each clansman and lair dragon was last seen. Its columns stay held even while it isn't loaded,
        /// so one that wandered into a column that then unloaded is loaded back with it instead of being lost.</summary>
        Dictionary<long, double[]> lastSeen = new();
        static HashSet<long> awake = new();
        static object harmony;
        static Type harmonyType;
        double lastWake, lastLoad, lastRelease;
        public string Status = "off";

        public WorldKeeper(ICoreServerAPI api, Func<WyrmbondConfig> cfg)
        {
            sapi = api;
            this.cfg = cfg;
            // Live view of the columns we hold, keyed (cx << 32) | (uint)cz, so other mods don't unload them under us.
            api.ObjectCache["wyrmbond.heldColumns"] = forced.Keys;
            if (cfg().KeepWorldAlive) Install();
            var data = api.WorldManager.SaveGame.GetData(SaveKey);
            if (data != null && cfg().KeepLoadedRadius > 0)
                foreach (var key in JsonConvert.DeserializeObject<long[]>(Encoding.UTF8.GetString(data)) ?? Array.Empty<long>())
                    if (forced.TryAdd(key, Now))
                        api.WorldManager.LoadChunkColumnPriority((int)(key >> 32), (int)(uint)key, new ChunkLoadOptions { KeepLoaded = true });
            var seen = api.WorldManager.SaveGame.GetData(SaveKey + "-seen");
            if (seen != null) lastSeen = JsonConvert.DeserializeObject<Dictionary<long, double[]>>(Encoding.UTF8.GetString(seen)) ?? new();
            api.Event.GameWorldSave += () =>
            {
                api.WorldManager.SaveGame.StoreData(SaveKey, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(forced.Keys.ToArray())));
                api.WorldManager.SaveGame.StoreData(SaveKey + "-seen", Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(lastSeen)));
            };
            api.Event.RegisterGameTickListener(Tick, 1000, 1300);
        }

        double Now => sapi.World.ElapsedMilliseconds / 1000.0;
        LoadGovernor Gov => WyrmbondSystem.Instance?.Governor;

        // ---------------- Harmony, by reflection ----------------
        void Install()
        {
            if (harmony != null) return;
            try
            {
                harmonyType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("HarmonyLib.Harmony", false)).FirstOrDefault(t => t != null);
                var hmType = harmonyType?.Assembly.GetType("HarmonyLib.HarmonyMethod");
                if (harmonyType == null || hmType == null) { Status = "Harmony not found: creatures freeze when no player is near"; sapi.Logger.Warning("[wyrmbond] " + Status); return; }
                harmony = Activator.CreateInstance(harmonyType, "wyrmbond.keeper");
                var patch = harmonyType.GetMethods().FirstOrDefault(m => m.Name == "Patch" && m.GetParameters().FirstOrDefault()?.ParameterType == typeof(MethodBase));
                object Hm(string name) => Activator.CreateInstance(hmType, typeof(WorldKeeper).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
                void Patch(MethodBase original, string postfix)
                {
                    var ps = patch.GetParameters();
                    var args = new object[ps.Length];
                    for (int i = 0; i < ps.Length; i++) args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
                    args[0] = original;
                    args[Array.FindIndex(ps, p => p.Name == "postfix")] = Hm(postfix);
                    patch.Invoke(harmony, args);
                }
                Patch(typeof(Entity).GetProperty(nameof(Entity.AlwaysActive)).GetGetMethod(), nameof(AlwaysActivePostfix));
                var phys = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Vintagestory.Server.PhysicsManager", false)).FirstOrDefault(t => t != null);
                var track = phys?.GetMethod("UpdateTrackedEntityState", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (track != null) Patch(track, nameof(TrackPostfix));
                else sapi.Logger.Warning("[wyrmbond] PhysicsManager.UpdateTrackedEntityState not found: far-off orks will think but not move.");
                Status = "on";
                sapi.Logger.Notification("[wyrmbond] Ork clans and dragon lairs keep living when no player is near (KeepWorldAlive).");
            }
            catch (Exception e) { Status = "failed: " + e.Message; sapi.Logger.Error("[wyrmbond] Could not keep creatures awake: {0}", e); }
        }

        public static void Uninstall()
        {
            try { harmonyType?.GetMethod("UnpatchAll", new[] { typeof(string) })?.Invoke(harmony, new object[] { "wyrmbond.keeper" }); } catch { }
            harmony = null; awake = new();
        }

        static void AlwaysActivePostfix(Entity __instance, ref bool __result)
        {
            if (!__result && awake.Contains(__instance.EntityId)) __result = true;
        }

        static void TrackPostfix(Entity __0)
        {
            if (__0 != null && __0.IsTracked == 0 && awake.Contains(__0.EntityId)) __0.IsTracked = 1;
        }

        // ---------------- ticking ----------------
        void Tick(float dt)
        {
            var c = cfg();
            var mod = WyrmbondSystem.Instance;
            if (mod == null || !c.KeepWorldAlive) { if (awake.Count > 0) awake = new(); return; }
            double now = Now;
            double factor = Gov?.Factor ?? 1;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // Who we keep alive: bodied clansmen and their captives, lair dragons, dragons with eggs or young about.
            var anchors = new List<Entity>();
            var points = new List<(Vec3d at, int radius)>();
            var wanted = new HashSet<long>();
            int cs = GlobalConstants.ChunkSize;
            if (mod.Clans != null)
                foreach (var clan in mod.Clans.Clans)
                {
                    foreach (var id in clan.Bodied) { wanted.Add(id); var e = sapi.World.GetEntityById(id); if (e != null && e.Alive) anchors.Add(e); }
                    foreach (var key in clan.Captives) if (key.StartsWith("e:") && long.TryParse(key.Substring(2), out long cid)) { var e = sapi.World.GetEntityById(cid); if (e != null && e.Alive && e is not EntityPlayer) anchors.Add(e); }
                    // The camp, its mine and its forge yard.
                    double reach = Math.Max(48, c.Clans.MineOffset + Wyrmbond.Core.MinePlanner.Radius(clan.Population, c.Clans) + 8);
                    points.Add((new Vec3d(clan.X, clan.Y, clan.Z), (int)Math.Ceiling(reach / cs)));
                }
            if (mod.Lairs != null)
                foreach (var l in mod.Lairs.Lairs)
                {
                    points.Add((new Vec3d(l.X, l.Y, l.Z), 1));
                    wanted.Add(l.EntityId);
                    var e = sapi.World.GetEntityById(l.EntityId);
                    if (e != null && e.Alive) anchors.Add(e);
                }
            int tracked = anchors.Count;
            // Bill 12-08: every NPC of ours loads and holds the chunks around it while it is active.
            // Dragons: every one with a mind or a bond is held where it is. Those that are somebody (a lair, a mate,
            // young, a bond) are also remembered, so their column is loaded again if it drops.
            foreach (var e in sapi.World.LoadedEntities.Values)
            {
                if (!e.Alive) continue;
                bool tamed = e.WatchedAttributes.GetBool("wyrmbondTamed");
                if (!tamed && !e.WatchedAttributes.HasAttribute("wyrmbondMind")) continue;
                anchors.Add(e);
                var mind = e.WatchedAttributes.GetTreeAttribute("wyrmbondMind");
                bool somebody = tamed || e.WatchedAttributes.HasAttribute("wyrmbondLair") || e.WatchedAttributes.HasAttribute("wyrmbondYoung")
                    || (mind != null && mind.GetLong("mate") != 0);
                if (somebody) wanted.Add(e.EntityId);
            }
            // Warbands: every ork and goblin the director follows holds its chunks while it is loaded; members of a
            // band that has formed are remembered like clansmen.
            if (mod.Warbands != null)
            {
                foreach (var id in mod.Warbands.Tracked)
                {
                    var e = sapi.World.GetEntityById(id);
                    if (e != null && e.Alive) anchors.Add(e);
                }
                foreach (var band in mod.Warbands.Bands)
                    if (band.Members.Count > 1)
                        foreach (var f in band.Members) wanted.Add(f.Id);
            }
            anchors = anchors.GroupBy(a => a.EntityId).Select(g => g.First()).ToList();

            // Wake them and what's around them (prey, enemies, captives), every second, slower under load.
            if (now - lastWake >= 1 / Math.Max(0.2, factor))
            {
                lastWake = now;
                var next = new HashSet<long>();
                int r = c.WakeRadius;
                foreach (var a in anchors)
                {
                    next.Add(a.EntityId);
                    Wake(a);
                    foreach (var e in sapi.World.GetEntitiesAround(a.Pos.XYZ, r, r, x => x.Alive && x is EntityAgent && x is not EntityPlayer))
                        if (next.Add(e.EntityId)) Wake(e);
                }
                awake = next;
            }

            foreach (var a in anchors) if (wanted.Contains(a.EntityId)) lastSeen[a.EntityId] = new[] { a.Pos.X, a.Pos.Y, a.Pos.Z };
            foreach (var id in lastSeen.Keys.ToList()) if (!wanted.Contains(id)) lastSeen.Remove(id);

            // Chunks: every 2 s, wider rings around camps and lairs, the configured radius around each member where it
            // is now, or where it was last seen if its column unloaded (loading it brings the member back).
            // Every 2 s on an idle server, slower under load (shared governor); no cap on how many.
            if (c.KeepLoadedRadius > 0 && now - lastLoad >= 2 / Math.Max(0.1, factor))
            {
                lastLoad = now;
                foreach (var (at, radius) in points) KeepLoaded(at, Math.Max(radius, c.KeepLoadedRadius));
                foreach (var a in anchors) KeepLoaded(a.Pos.XYZ, c.KeepLoadedRadius);
                foreach (var kv in lastSeen) KeepLoaded(new Vec3d(kv.Value[0], kv.Value[1], kv.Value[2]), c.KeepLoadedRadius);
            }
            if (now - lastRelease >= 30) { lastRelease = now; Release(now); }
            Status = $"on: {anchors.Count(a => wanted.Contains(a.EntityId))} of {wanted.Count} clansmen, band members and dragons loaded, {anchors.Count} NPCs holding chunks, {awake.Count} creatures awake, {forced.Count} chunk columns held";
            Gov?.Spent(sw.Elapsed.TotalMilliseconds);
        }

        static void Wake(Entity e)
        {
            if (e.State != EnumEntityState.Active) e.State = EnumEntityState.Active;
            if (e.IsTracked == 0) e.IsTracked = 1;
        }

        void KeepLoaded(Vec3d at, int r)
        {
            int cs = GlobalConstants.ChunkSize, cx = (int)Math.Floor(at.X / cs), cz = (int)Math.Floor(at.Z / cs);
            for (int dx = -r; dx <= r; dx++)
                for (int dz = -r; dz <= r; dz++)
                    Hold(cx + dx, cz + dz);
        }

        /// <summary>
        /// A load request has no effect on a column that is already loaded, so its KeepLoaded never took and the game
        /// unloaded "held" columns with our NPCs in them (found by the Holy Order in bench0883, holyorder 0.8.85). An
        /// already-loaded column gets the server chunk's own keep-loaded flag set directly; one that has gone is asked for again.
        /// </summary>
        void Hold(int cx, int cz)
        {
            long key = ((long)cx << 32) | (uint)cz;
            bool had = forced.ContainsKey(key);
            forced[key] = Now;
            bool loaded = sapi.WorldManager.GetMapChunk(cx, cz) != null;
            if (!loaded) sapi.WorldManager.LoadChunkColumnPriority(cx, cz, new ChunkLoadOptions { KeepLoaded = true });
            else if (!had) MarkKeepLoaded(cx, cz, true);
        }

        static readonly Dictionary<Type, MemberInfo> keepLoadedMember = new();
        bool keepLoadedReported;

        /// <summary>
        /// Sets the server chunk's keep-loaded flag (what ChunkLoadOptions.KeepLoaded sets on a fresh load). The server
        /// chunk type isn't in the API, so the first bool field or property with "KeepLoaded" in its name is used; logged once.
        /// </summary>
        void MarkKeepLoaded(int cx, int cz, bool keep)
        {
            int cs = GlobalConstants.ChunkSize, height = sapi.WorldManager.MapSizeY / cs;
            for (int cy = 0; cy < height; cy++)
            {
                var c = sapi.WorldManager.GetChunk(cx, cy, cz);
                if (c == null) continue;
                var t = c.GetType();
                if (!keepLoadedMember.TryGetValue(t, out var m))
                {
                    const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    m = (MemberInfo)t.GetFields(all).FirstOrDefault(f => f.FieldType == typeof(bool) && f.Name.IndexOf("keeploaded", StringComparison.OrdinalIgnoreCase) >= 0)
                        ?? t.GetProperties(all).FirstOrDefault(p => p.PropertyType == typeof(bool) && p.CanWrite && p.Name.IndexOf("keeploaded", StringComparison.OrdinalIgnoreCase) >= 0);
                    keepLoadedMember[t] = m;
                    if (!keepLoadedReported)
                    {
                        keepLoadedReported = true;
                        sapi.Logger.Notification("[wyrmbond] keep-loaded flag on {0}: {1}", t.FullName, m?.Name ?? "NONE FOUND (held columns may unload; they are asked for again)");
                    }
                }
                try
                {
                    if (m is FieldInfo fi) fi.SetValue(c, keep);
                    else if (m is PropertyInfo pi) pi.SetValue(c, keep);
                }
                catch { }
            }
        }

        /// <summary>Columns another mod holds (Holy Order publishes "holyorder.heldColumns"): never unload those.</summary>
        bool HeldByOthers(long key)
        {
            foreach (var name in new[] { "holyorder.heldColumns" })
                if (sapi.ObjectCache.TryGetValue(name, out var o) && o is ICollection<long> set && set.Contains(key)) return true;
            return false;
        }

        void Release(double now)
        {
            int cs = GlobalConstants.ChunkSize;
            var players = sapi.World.AllOnlinePlayers.Where(p => p.Entity != null).Select(p => ((int)p.Entity.Pos.X / cs, (int)p.Entity.Pos.Z / cs)).ToList();
            foreach (var (key, t) in forced.ToList())
            {
                if (now - t < cfg().KeepLoadedIdleSeconds) continue;
                forced.Remove(key);
                if (HeldByOthers(key)) continue;
                int cx = (int)(key >> 32), cz = (int)(uint)key;
                MarkKeepLoaded(cx, cz, false);
                if (players.Any(p => Math.Abs(p.Item1 - cx) <= 12 && Math.Abs(p.Item2 - cz) <= 12)) continue;
                sapi.WorldManager.UnloadChunkColumn(cx, cz);
            }
        }

        public void LoadThen(Vec3d at, int r, Action then)
        {
            int cs = GlobalConstants.ChunkSize, cx = (int)Math.Floor(at.X / cs), cz = (int)Math.Floor(at.Z / cs);
            for (int dx = -r; dx <= r; dx++)
                for (int dz = -r; dz <= r; dz++)
                    forced[((long)(cx + dx) << 32) | (uint)(cz + dz)] = Now;
            sapi.WorldManager.LoadChunkColumnPriority(cx - r, cz - r, cx + r, cz + r, new ChunkLoadOptions { KeepLoaded = true, OnLoaded = then });
        }
    }
}
