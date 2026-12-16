using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Wyrmbond.Core;
using Wyrmbond.Mod.Behaviors;

namespace Wyrmbond.Mod.Systems
{
    /// <summary>
    /// Ork clans: wild Fantasy Creatures ork bands settle (in ruins when they find one), fell trees with bare hands,
    /// raise a log camp, hunt and forage, bear children from the food they bring home, claim land, and go to war:
    /// on intruders first, rival clans next, and on each other when no one else is left.
    /// Off by one switch (EnableOrkClans). No items, stats or bodies from nothing: founders are wild orks that were
    /// already in the world, every child costs food, and bodies beyond the CPU cap wait off-screen in the camp.
    /// </summary>
    public partial class OrkClanSystem
    {
        const string SaveKey = "wyrmbond-clans";
        readonly ICoreServerAPI sapi;
        readonly Func<WyrmbondConfig> cfgf;
        public List<ClanState> Clans = new();
        readonly Dictionary<int, ClanRuntime> runtime = new();
        readonly Random rng = new();
        double blockTokens;
        double lastFoundingCheckMs;
        static readonly System.Reflection.FieldInfo HarvestedBlockCodeField =
            typeof(BlockBehaviorHarvestable).GetField("harvestedBlockCode", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        partial class ClanRuntime
        {
            public List<PlanBlock> Plan = new();
            public int PlanForPop = -1;
            public Dictionary<(int, int), int> BaseY = new();
            public Dictionary<int, long> Reserved = new();
            public List<BlockPos> Logs = new();
            public List<BlockPos> Berries = new();
            public int ScanCursor;
            public HashSet<long> Failed = new();
            public int RoundRobin;
            public double LastDefenseMs;
            public double LastAnimalScanMs;
            public List<long> Animals = new();
        }

        WyrmbondConfig Cfg => cfgf();
        ClanSettings S => Cfg.Clans;

        public OrkClanSystem(ICoreServerAPI sapi, Func<WyrmbondConfig> cfg)
        {
            this.sapi = sapi;
            this.cfgf = cfg;
            sapi.Event.SaveGameLoaded += Load;
            sapi.Event.GameWorldSave += Save;
            sapi.Event.OnEntityDeath += OnEntityDeath;
            sapi.Event.OnEntityDespawn += OnEntityDespawn;
            sapi.Event.RegisterGameTickListener(Tick, (int)(cfg().ClanTickSeconds * 1000), 900);
            InitOrderHooks();
        }

        void Load()
        {
            try
            {
                var data = sapi.WorldManager.SaveGame.GetData(SaveKey);
                if (data != null) Clans = JsonConvert.DeserializeObject<List<ClanState>>(Encoding.UTF8.GetString(data)) ?? new();
            }
            catch (Exception e)
            {
                sapi.Logger.Error("[wyrmbond] Could not read ork clans, starting fresh: {0}", e.Message);
                Clans = new();
            }
            PublishOrderState();
        }

        void Save() => sapi.WorldManager.SaveGame.StoreData(SaveKey, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(Clans)));

        public ClanState Get(int id) => Clans.FirstOrDefault(c => c.Id == id);
        ClanRuntime Rt(ClanState c) => runtime.TryGetValue(c.Id, out var r) ? r : runtime[c.Id] = new ClanRuntime();
        double NowDays => sapi.World.Calendar.TotalDays;
        double NowHours => sapi.World.Calendar.TotalHours;
        long NowMs => sapi.World.ElapsedMilliseconds;

        public static bool IsClansman(Entity e) => e?.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey) > 0;

        // ======================= ticking =======================
        void Tick(float dt)
        {
            if (!Cfg.EnableOrkClans) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double rate = Cfg.OrkBlockChangesPerSecond * Factor;
            blockTokens = Math.Min(Math.Max(1, rate * 2), blockTokens + dt * rate);
            FoldFarBodies();

            if (NowMs - lastFoundingCheckMs > 20000)
            {
                lastFoundingCheckMs = NowMs;
                TryFoundFromWild();
            }

            foreach (var clan in Clans.ToList())
            {
                if (clan.LastTickDays < 0) clan.LastTickDays = NowDays;
                double days = NowDays - clan.LastTickDays;
                if (days >= 0.25)
                {
                    clan.LastTickDays = NowDays;
                    DailyStep(clan, days);
                }
                ClanTick(clan);
            }
            Clans.RemoveAll(c => c.Population <= 0 && NowDays - c.FoundedDays > 0.5);
            Gov?.Spent(sw.Elapsed.TotalMilliseconds);
        }

        bool CampLoaded(ClanState c) => sapi.WorldManager.GetChunk(new BlockPos((int)c.X, (int)c.Y, (int)c.Z, c.Dimension)) != null;

        List<Entity> LoadedMembers(ClanState c)
        {
            var list = new List<Entity>();
            foreach (var id in c.Bodied)
            {
                var e = sapi.World.GetEntityById(id);
                if (e != null && e.Alive) list.Add(e);
            }
            return list;
        }

        int BodiedGlobal => Clans.Sum(c => c.Bodied.Count);
        LoadGovernor Gov => WyrmbondSystem.Instance?.Governor;
        double Factor => Gov?.Factor ?? 1;

        /// <summary>
        /// May this clan put another body into the world now? No fixed cap unless the admin set one: the server must have
        /// headroom, and a player must be near enough to see it (bodies far from everyone are wasted CPU).
        /// </summary>
        bool BodyRoom(ClanState clan)
        {
            if (S.BodiedCapPerClan > 0 && clan.Bodied.Count >= S.BodiedCapPerClan) return false;
            if (S.BodiedCapGlobal > 0 && BodiedGlobal >= S.BodiedCapGlobal) return false;
            if (!CampLoaded(clan)) return false;
            // A world kept alive without players: the camp's own few always have bodies; more need headroom.
            if (Cfg.KeepWorldAlive) return clan.Bodied.Count < S.MinBodiesPerClan || Factor >= 0.6;
            if (Factor < 0.6) return false;
            return PlayerNear(clan.X, clan.Y, clan.Z, S.LodDistance);
        }

        bool PlayerNear(double x, double y, double z, double range)
        {
            foreach (var p in sapi.World.AllOnlinePlayers)
            {
                var e = p.Entity;
                if (e == null) continue;
                double dx = e.Pos.X - x, dz = e.Pos.Z - z;
                if (dx * dx + dz * dz <= range * range) return true;
            }
            return false;
        }

        double lastFoldMs;

        /// <summary>Level of detail: under load, orks no player can see go back into the camp as off-screen members.</summary>
        void FoldFarBodies()
        {
            // With the world kept alive, only real overload folds bodies, and each clan keeps its first few.
            double below = Cfg.KeepWorldAlive ? 0.15 : 0.4;
            if (Factor >= below || NowMs - lastFoldMs < 5000) return;
            lastFoldMs = NowMs;
            int budget = Math.Max(4, (int)((below - Factor) * 60));
            int folded = 0;
            foreach (var clan in Clans)
            {
                var loaded = LoadedMembers(clan);
                int keep = Cfg.KeepWorldAlive ? S.MinBodiesPerClan : 0;
                foreach (var e in loaded)
                {
                    if (budget <= 0) break;
                    if (clan.Bodied.Count <= keep) break;
                    var m = e.GetBehavior<EntityBehaviorClansman>();
                    if (m == null || m.Job == ClanJob.Raid || m.Carried != null || TaskTargets.InCombat(e)) continue;
                    if (PlayerNear(e.Pos.X, e.Pos.Y, e.Pos.Z, S.LodDistance)) continue;
                    clan.Bodied.Remove(e.EntityId);
                    clan.OffScreen++;
                    sapi.World.DespawnEntity(e, new EntityDespawnData { Reason = EnumDespawnReason.Removed });
                    budget--; folded++;
                }
            }
            if (folded > 0) sapi.Logger.Notification("[wyrmbond] Load headroom {0:0.00}: folded {1} far-off orks into their camps as off-screen members.", Factor, folded);
        }

        void ClanTick(ClanState clan)
        {
            DropBlighted(clan);
            var members = LoadedMembers(clan);
            if (members.Count == 0 && !CampLoaded(clan)) return;
            var rt = Rt(clan);

            // A body is free and the camp is loaded: an off-screen member steps out.
            if (clan.OffScreen > 0 && BodyRoom(clan))
            {
                if (SpawnMember(clan, new Vec3d(clan.X + rng.Next(-3, 4), clan.Y + 0.5, clan.Z + rng.Next(-3, 4)), adult: true, sourceMother: null) != null)
                    clan.OffScreen--;
            }

            DefendLand(clan, rt, members);
            ManageRaid(clan, members);
            OrderTick(clan, rt, members);
            ScanStep(clan, rt);
            Stage2Tick(clan, rt, members);
            Stage3Tick(clan, rt, members);

            // Nobody strays far from the land unless raiding or leading a captive: a hunt or a wander that ran off is called home.
            double leash = ClanRules.TerritoryRadius(clan, S) + S.LeashBeyondLand;
            foreach (var e in members)
            {
                var cm = e.GetBehavior<EntityBehaviorClansman>();
                if (cm == null || cm.Job is ClanJob.Raid or ClanJob.Escort or ClanJob.Home or ClanJob.Parley) continue;
                double dx = e.Pos.X - clan.X, dz = e.Pos.Z - clan.Z;
                if (dx * dx + dz * dz > leash * leash) cm.Assign(ClanJob.Home);
            }

            // Hand out work, a few members per tick.
            int n = Math.Min(Math.Max(2, (int)(Cfg.ClanMembersPerTick * Factor)), members.Count);
            for (int i = 0; i < n; i++)
            {
                rt.RoundRobin = (rt.RoundRobin + 1) % Math.Max(1, members.Count);
                var m = members[rt.RoundRobin].GetBehavior<EntityBehaviorClansman>();
                if (m == null || m.Busy) continue;
                AssignJob(clan, rt, m, rt.RoundRobin);
            }
        }

        // ======================= founding =======================
        void TryFoundFromWild()
        {
            if (S.MaxClans > 0 && Clans.Count >= S.MaxClans) return;
            if (Factor < 0.5) return;
            var wild = sapi.World.LoadedEntities.Values
                .Where(e => e.Alive && !IsClansman(e) && Glob.MatchAny(Cfg.ClanOrkCodes, e.Code.ToString()))
                .ToList();
            if (wild.Count < S.FoundingMinBand) return;
            var fighters = wild.Select(e => new Fighter { Id = e.EntityId, X = e.Pos.X, Y = e.Pos.Y, Z = e.Pos.Z, MaxHealth = 1 }).ToList();
            foreach (var band in WarbandRules.Group(fighters, Cfg.Warband))
            {
                if (!ClanRules.CanFound(band.Leader.X, band.Leader.Z, Clans, band.Members.Count, S)) continue;
                var ents = band.Members.Select(m => sapi.World.GetEntityById(m.Id)).Where(e => e != null).ToList();
                Found(ents, null);
                return; // one per check
            }
        }

        public ClanState Found(List<Entity> founders, Vec3d at)
        {
            if (founders.Count == 0) return null;
            var lead = founders[0];
            var center = at ?? lead.Pos.XYZ;
            var camp = FindRuin(center.AsBlockPos, S.RuinSearchRadius) ?? center.AsBlockPos;
            int y = SolidGroundY(sapi.World.BlockAccessor, camp.X, camp.Z, camp.dimension);
            if (y > 2) camp.Y = y + 1;
            // 0.5.23: no ground read (column not loaded yet) and the founders themselves at the world's floor: no clan here.
            if (camp.Y <= 2)
            {
                sapi.Logger.Warning("[wyrmbond] Ork clan not founded at {0} {1} {2}: no ground under the founders (chunk not loaded yet?)", camp.X, camp.Y, camp.Z);
                return null;
            }

            var clan = new ClanState
            {
                Id = Clans.Count == 0 ? 1 : Clans.Max(c => c.Id) + 1,
                Name = OrkNames.Tribe(rng),
                X = camp.X + 0.5, Y = camp.Y, Z = camp.Z + 0.5, Dimension = lead.Pos.Dimension,
                FoundedDays = NowDays,
                LastTickDays = NowDays,
                BodyCode = lead.Code.ToString(),
                Bloodlust = 30,
            };
            // Make sure ids from a removed clan aren't reused while its orks still carry the old id.
            while (Clans.Any(c => c.Id == clan.Id)) clan.Id++;
            Clans.Add(clan);

            int i = 0;
            foreach (var e in founders)
            {
                Enlist(e, clan, sex: i++ % 2 == 0 ? "m" : "f", bornDays: NowDays - S.GrowUpDays * 3);
                e.GetBehavior<EntityBehaviorClansman>()?.Assign(ClanJob.Home);
            }
            sapi.Logger.Notification("[wyrmbond] Ork clan {0} (#{1}) founded by {2} orks at {3:0} {4:0} {5:0}{6}", clan.Name, clan.Id, founders.Count, clan.X, clan.Y, clan.Z, camp == center.AsBlockPos ? "" : " in a ruin");
            return clan;
        }

        /// <summary>
        /// The top solid, walkable block of a column: the rain map stops at tree crowns, so leaves, logs and plants are skipped.
        /// </summary>
        public static int SolidGroundY(IBlockAccessor ba, int x, int z, int dim = 0)
        {
            int y = ba.GetRainMapHeightAt(x, z);
            var p = new BlockPos(x, y, z, dim);
            for (; y > 1; y--)
            {
                p.Y = y;
                var b = ba.GetBlock(p);
                if (b.Id == 0 || b.Replaceable >= 5000 || b.IsLiquid()) continue;
                if (b.BlockMaterial is EnumBlockMaterial.Leaves or EnumBlockMaterial.Wood or EnumBlockMaterial.Plant) continue;
                if (!b.SideSolid[BlockFacing.UP.Index]) continue;
                return y;
            }
            return ba.GetRainMapHeightAt(x, z);
        }

        void Enlist(Entity e, ClanState clan, string sex, double bornDays)
        {
            var w = e.WatchedAttributes;
            w.SetInt(EntityBehaviorClansman.ClanKey, clan.Id);
            if (!w.HasAttribute("wyrmbondSex")) w.SetString("wyrmbondSex", sex);
            if (!w.HasAttribute("wyrmbondBornDays")) w.SetDouble("wyrmbondBornDays", bornDays);
            if (!w.HasAttribute("wyrmbondName")) w.SetString("wyrmbondName", OrkNames.Person(rng));
            w.SetString("wyrmbondClanName", clan.Name);
            if (!clan.Bodied.Contains(e.EntityId)) clan.Bodied.Add(e.EntityId);
            e.GetBehavior<EntityBehaviorClansman>()?.MakePersistent();
        }

        BlockPos FindRuin(BlockPos c, int radius)
        {
            var ba = sapi.World.BlockAccessor;
            var hits = new List<(int, int)>();
            var pos = new BlockPos(c.dimension);
            for (int dx = -radius; dx <= radius; dx += 2)
                for (int dz = -radius; dz <= radius; dz += 2)
                {
                    int x = c.X + dx, z = c.Z + dz;
                    int h = ba.GetRainMapHeightAt(x, z);
                    if (h <= 0) continue;
                    for (int y = h - 8; y <= h + 1; y++)
                    {
                        pos.Set(x, y, z);
                        var b = ba.GetBlock(pos);
                        if (b.Id != 0 && Glob.MatchAny(Cfg.RuinBlocks, b.Code.ToString())) { hits.Add((dx, dz)); break; }
                    }
                }
            var cell = RuinRules.BestCell(hits);
            return cell == null ? null : new BlockPos(c.X + cell.Value.dx, c.Y, c.Z + cell.Value.dz, c.dimension);
        }

        Entity SpawnMember(ClanState clan, Vec3d at, bool adult, Entity sourceMother)
        {
            var type = sapi.World.GetEntityType(new AssetLocation(sourceMother?.Code.ToString() ?? clan.BodyCode ?? "fantasycreatures:ork-normal"));
            if (type == null) return null;
            var e = sapi.World.ClassRegistry.CreateEntity(type);
            e.Pos.SetPos(at);
            e.Pos.Dimension = clan.Dimension;
            var w = e.WatchedAttributes;
            w.SetInt(EntityBehaviorClansman.ClanKey, clan.Id);
            w.SetString("wyrmbondSex", rng.Next(2) == 0 ? "m" : "f");
            w.SetDouble("wyrmbondBornDays", adult ? NowDays - S.GrowUpDays * 2 : NowDays);
            w.SetString("wyrmbondName", OrkNames.Person(rng));
            w.SetString("wyrmbondClanName", clan.Name);
            sapi.World.SpawnEntity(e);
            clan.Bodied.Add(e.EntityId);
            return e;
        }

        // ======================= days: food, births, war =======================
        void DailyStep(ClanState clan, double days)
        {
            ClanRules.Upkeep(clan, days, S, out int bodiedStarving);
            var members = LoadedMembers(clan);
            foreach (var e in members.OrderBy(m => m.GetBehavior<EntityBehaviorClansman>()?.BornDays ?? 0).Take(bodiedStarving))
            {
                e.Die(EnumDespawnReason.Death, new DamageSource { Source = EnumDamageSource.Internal, Type = EnumDamageType.Hunger });
            }

            var cms = members.Select(m => m.GetBehavior<EntityBehaviorClansman>()).Where(b => b != null && !b.IsYoung(NowDays, S.GrowUpDays)).ToList();
            var mothers = cms.Where(b => b.IsFemale).Select(b => b.entity.EntityId).ToList();
            int fathers = cms.Count(b => !b.IsFemale);
            // Off-screen fathers count when no body is loaded.
            if (members.Count == 0 && clan.OffScreen > 1) fathers = 1;
            // Births are rolled once per in-game day (MaxBirthsPerDay is per day, the step runs four times a day).
            bool newDay = (int)NowDays != (int)(NowDays - days);
            var born = newDay ? ClanRules.Births(clan, mothers, fathers, clan.OffScreen, NowDays, S) : new List<long>();
            foreach (var mother in born)
            {
                var mEnt = mother != 0 ? sapi.World.GetEntityById(mother) : null;
                bool room = BodyRoom(clan);
                if (room && mEnt != null && SpawnMember(clan, mEnt.Pos.XYZ, adult: false, sourceMother: mEnt) != null) continue;
                clan.OffScreen++;
            }

            SlaveDay(clan, days);
            ClanRules.Bloodlust(clan, days, S);
            if (OrderDay(clan, days)) return;
            var intent = ClanRules.DecideWar(clan, Clans, S, out var target);
            if (intent != ClanIntent.Settle && clan.RaidTargetClan == 0)
            {
                // Orks would rather fight outsiders than kin: Holy Order land in reach beats splitting, and beats a farther rival.
                var realm = NearestOrderRealm(clan);
                if (realm != null)
                {
                    double realmD = Math.Sqrt((realm[0] - clan.X) * (realm[0] - clan.X) + (realm[1] - clan.Z) * (realm[1] - clan.Z));
                    double rivalD = target == null ? double.MaxValue : Math.Sqrt((target.X - clan.X) * (target.X - clan.X) + (target.Z - clan.Z) * (target.Z - clan.Z));
                    if (intent == ClanIntent.Split || realmD < rivalD) { StartOrderRaid(clan, realm); return; }
                }
            }
            switch (intent)
            {
                case ClanIntent.Raid: StartRaid(clan, target); break;
                case ClanIntent.Split: Split(clan); break;
            }
        }

        void StartRaid(ClanState clan, ClanState target)
        {
            clan.AtWarWith = target.Id;
            target.AtWarWith = clan.Id;
            bool ours = CampLoaded(clan), theirs = CampLoaded(target);
            var members = LoadedMembers(clan).Where(e => !(e.GetBehavior<EntityBehaviorClansman>()?.IsYoung(NowDays, S.GrowUpDays) ?? true)).ToList();

            if (!ours && !theirs)
            {
                // Nobody is watching either camp: settle it by numbers. Only off-screen members can fall here.
                double a = ClanRules.Strength(clan) * (0.7 + rng.NextDouble() * 0.6);
                double d = ClanRules.Strength(target) * 1.2 * (0.7 + rng.NextDouble() * 0.6);
                var loser = a > d ? target : clan;
                int losses = Math.Min(loser.OffScreen, Math.Max(1, (int)(Math.Abs(a - d) / 2)));
                loser.OffScreen -= losses;
                loser.Died += losses;
                ClanRules.Fought(clan, NowDays, S);
                ClanRules.Fought(target, NowDays, S);
                sapi.Logger.Notification("[wyrmbond] {0} raided {1} far from any player; {2} lost {3}", clan.Name, target.Name, loser.Name, losses);
                return;
            }
            if (ours && !theirs) return; // marching into unloaded land would freeze them; wait until someone is near

            int want = ClanRules.RaidPartySize(members.Count + clan.OffScreen, S);
            var party = new List<Entity>(members.Take(want));
            if (!ours)
            {
                // Their warriors walked here off-screen: they appear at the edge of the enemy's land.
                double ang = Math.Atan2(clan.Z - target.Z, clan.X - target.X);
                double r = ClanRules.TerritoryRadius(target, S) + 8;
                while (party.Count < want && clan.OffScreen > 0 && (S.BodiedCapPerClan <= 0 || clan.Bodied.Count < S.BodiedCapPerClan) && Factor >= 0.6)
                {
                    var at = new Vec3d(target.X + Math.Cos(ang) * r + rng.Next(-4, 5), target.Y, target.Z + Math.Sin(ang) * r + rng.Next(-4, 5));
                    int h = sapi.World.BlockAccessor.GetRainMapHeightAt((int)at.X, (int)at.Z);
                    if (h > 0) at.Y = h + 1;
                    var e = SpawnMember(clan, at, adult: true, sourceMother: null);
                    if (e == null) break;
                    clan.OffScreen--;
                    party.Add(e);
                }
            }
            if (party.Count == 0) return;
            clan.RaidTargetClan = target.Id;
            clan.RaidUntilHours = NowHours + S.RaidHours;
            foreach (var e in party) e.GetBehavior<EntityBehaviorClansman>()?.Assign(ClanJob.Raid, targetId: target.Id);
            sapi.Logger.Notification("[wyrmbond] {0} sends {1} warriors to raid {2}", clan.Name, party.Count, target.Name);
        }

        void ManageRaid(ClanState clan, List<Entity> members)
        {
            if (clan.RaidTargetClan == 0 || clan.RaidTargetClan == -2) return; // -2: a pitched battle, run by ManageBattle
            var party = members.Where(e => e.GetBehavior<EntityBehaviorClansman>()?.Job == ClanJob.Raid).ToList();
            var target = clan.RaidTargetClan > 0 ? Get(clan.RaidTargetClan) : null;
            bool targetGone = clan.RaidTargetClan > 0 && (target == null || target.Population == 0);
            if (NowHours > clan.RaidUntilHours || party.Count == 0 || targetGone)
            {
                clan.RaidTargetClan = 0;
                ClanRules.Fought(clan, NowDays, S);
                foreach (var e in party) e.GetBehavior<EntityBehaviorClansman>()?.Assign(ClanJob.Home);
            }
        }

        void Split(ClanState clan)
        {
            var members = LoadedMembers(clan);
            double ang = rng.NextDouble() * Math.PI * 2, dist = 160 + rng.Next(60);
            var at = new Vec3d(clan.X + Math.Cos(ang) * dist, clan.Y, clan.Z + Math.Sin(ang) * dist);
            var newClan = new ClanState
            {
                Id = Clans.Max(c => c.Id) + 1,
                Name = OrkNames.Tribe(rng),
                X = at.X, Y = at.Y, Z = at.Z, Dimension = clan.Dimension,
                FoundedDays = NowDays, LastTickDays = NowDays,
                BodyCode = clan.BodyCode,
                ParentClan = clan.Id,
                AtWarWith = clan.Id,
                Bloodlust = 100,
                Food = clan.Food / 2,
            };
            clan.Food -= newClan.Food;
            clan.AtWarWith = newClan.Id;
            clan.Bloodlust = 100;
            int h = sapi.World.BlockAccessor.GetRainMapHeightAt((int)at.X, (int)at.Z);
            if (h > 0) newClan.Y = h + 1;
            var ruin = h > 0 ? FindRuin(new BlockPos((int)at.X, (int)newClan.Y, (int)at.Z, clan.Dimension), S.RuinSearchRadius) : null;
            if (ruin != null) { newClan.X = ruin.X + 0.5; newClan.Z = ruin.Z + 0.5; int rh = sapi.World.BlockAccessor.GetRainMapHeightAt(ruin.X, ruin.Z); if (rh > 0) newClan.Y = rh + 1; }
            Clans.Add(newClan);

            newClan.OffScreen = clan.OffScreen / 2;
            clan.OffScreen -= newClan.OffScreen;
            var leaving = members.Where((e, i) => i % 2 == 1).ToList();
            foreach (var e in leaving)
            {
                clan.Bodied.Remove(e.EntityId);
                e.WatchedAttributes.SetInt(EntityBehaviorClansman.ClanKey, newClan.Id);
                e.WatchedAttributes.SetString("wyrmbondClanName", newClan.Name);
                newClan.Bodied.Add(e.EntityId);
                e.GetBehavior<EntityBehaviorClansman>()?.Assign(ClanJob.Home);
            }
            sapi.Logger.Notification("[wyrmbond] With no one else to fight, clan {0} split: {1} broke away with {2} orks and they are at war", clan.Name, newClan.Name, newClan.Population);
        }

        // ======================= Holy Order land =======================
        /// <summary>Holy Order realms as published by holyorder 0.7+: {x, z, radius, dimension}. Empty if holyorder isn't installed.</summary>
        List<double[]> OrderRealms()
        {
            if (sapi.ObjectCache.TryGetValue("holyorder.territories", out var o) && o is List<double[]> list) return list;
            return new List<double[]>();
        }

        public bool InOrderLand(double x, double z, int dim)
        {
            foreach (var r in OrderRealms())
            {
                if (r.Length < 3) continue;
                if (r.Length >= 4 && (int)r[3] != dim) continue;
                if ((r[0] - x) * (r[0] - x) + (r[1] - z) * (r[1] - z) <= r[2] * r[2]) return true;
            }
            return false;
        }

        double[] NearestOrderRealm(ClanState c)
        {
            double[] best = null; double bd = double.MaxValue;
            foreach (var r in OrderRealms())
            {
                if (r.Length < 3 || (r.Length >= 4 && (int)r[3] != c.Dimension)) continue;
                double d = Math.Sqrt((r[0] - c.X) * (r[0] - c.X) + (r[1] - c.Z) * (r[1] - c.Z)) - r[2];
                if (d < bd) { bd = d; best = r; }
            }
            return best != null && bd <= S.RaidRange ? best : null;
        }

        void StartOrderRaid(ClanState clan, double[] realm)
        {
            if (!CampLoaded(clan)) return;
            var members = LoadedMembers(clan).Where(e => !(e.GetBehavior<EntityBehaviorClansman>()?.IsYoung(NowDays, S.GrowUpDays) ?? true)).ToList();
            int want = ClanRules.RaidPartySize(members.Count, S);
            if (want == 0) return;
            // March on the edge of their land nearest to us.
            double ang = Math.Atan2(clan.Z - realm[1], clan.X - realm[0]);
            double edge = Math.Max(0, realm[2] - 12);
            clan.RaidX = realm[0] + Math.Cos(ang) * edge;
            clan.RaidZ = realm[1] + Math.Sin(ang) * edge;
            clan.RaidTargetClan = -1;
            clan.RaidUntilHours = NowHours + S.RaidHours;
            foreach (var e in members.Take(want)) e.GetBehavior<EntityBehaviorClansman>()?.Assign(ClanJob.Raid, targetId: -1);
            sapi.Logger.Notification("[wyrmbond] {0} sends {1} warriors to raid Holy Order land near {2:0} {3:0}", clan.Name, want, clan.RaidX, clan.RaidZ);
        }

        // ======================= defense =======================
        void DefendLand(ClanState clan, ClanRuntime rt, List<Entity> members)
        {
            if (members.Count == 0 || NowMs - rt.LastDefenseMs < 3000) return;
            rt.LastDefenseMs = NowMs;
            double r = ClanRules.TerritoryRadius(clan, S);
            var intruders = sapi.World.GetEntitiesAround(new Vec3d(clan.X, clan.Y, clan.Z), (float)r, 24, e => IsEnemyOf(clan, e));
            if (intruders.Length == 0) return;
            var adults = members.Where(m => !(m.GetBehavior<EntityBehaviorClansman>()?.IsYoung(NowDays, S.GrowUpDays) ?? true)).ToList();
            foreach (var foe in intruders.Take(6))
            {
                foreach (var m in adults.OrderBy(m => m.Pos.SquareDistanceTo(foe.Pos)).Take(4))
                    TaskTargets.Alert(m, foe);
            }
        }

        /// <summary>
        /// Who orks treat as a foe. Players are fair game anywhere except inside Holy Order land (Bill: that's where
        /// players are safe), unless the orks are raiding there.
        /// </summary>
        public bool IsEnemyOf(ClanState clan, Entity e, bool raiding = false)
        {
            if (e == null || !e.Alive) return false;
            if (e.WatchedAttributes.GetString(EntityBehaviorCaptive.CaptiveKey) == clan.Id.ToString()) return false; // ours already
            if (IsMurmurFoe(e)) return true; // the blight is everyone's enemy
            if (e is EntityPlayer p)
            {
                var mode = (p.Player as IServerPlayer)?.WorldData.CurrentGameMode;
                if (mode != EnumGameMode.Survival) return false;
                return raiding || !InOrderLand(p.Pos.X, p.Pos.Z, p.Pos.Dimension);
            }
            int other = e.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey);
            if (other != 0) return other != clan.Id && (other == clan.AtWarWith || clan.Bloodlust >= 60);
            if (!Glob.MatchAny(Cfg.ClanEnemyCodes, e.Code.ToString())) return false;
            return raiding || !IsOrderMan(e) || OrderManIsFoe(clan, e);
        }

        // ======================= scanning =======================
        void ScanStep(ClanState clan, ClanRuntime rt)
        {
            if (rt.Logs.Count >= 24 && rt.Berries.Count >= 8) return;
            var ba = sapi.World.BlockAccessor;
            int r = (int)Math.Min(ClanRules.TerritoryRadius(clan, S) + 16, 96);
            int side = 2 * r + 1;
            int total = side * side;
            var pos = new BlockPos(clan.Dimension);
            for (int k = 0; k < 160; k++)
            {
                rt.ScanCursor = (rt.ScanCursor + 37) % total; // stride through the square so we don't hug one corner
                int dx = rt.ScanCursor % side - r, dz = rt.ScanCursor / side - r;
                int x = (int)clan.X + dx, z = (int)clan.Z + dz;
                int h = ba.GetRainMapHeightAt(x, z);
                if (h <= 0) continue;
                int ground = h;
                // Walk down through leaves/logs to the ground, noting logs an ork can reach (within 2 of the ground).
                for (int y = h; y > h - 24; y--)
                {
                    pos.Set(x, y, z);
                    var b = ba.GetBlock(pos);
                    if (b.Id == 0) continue;
                    string code = b.Code.ToString();
                    if (b.BlockMaterial == EnumBlockMaterial.Soil || b.BlockMaterial == EnumBlockMaterial.Stone || b.BlockMaterial == EnumBlockMaterial.Gravel || b.BlockMaterial == EnumBlockMaterial.Sand)
                    {
                        ground = y;
                        break;
                    }
                }
                for (int y = ground + 1; y <= ground + 2; y++)
                {
                    pos.Set(x, y, z);
                    var b = ba.GetBlock(pos);
                    if (b.Id == 0) continue;
                    string code = b.Code.ToString();
                    if (rt.Logs.Count < 32 && Glob.MatchAny(Cfg.ChoppableLogs, code) && !rt.Failed.Contains(pos.Key())) { rt.Logs.Add(pos.Copy()); break; }
                    if (rt.Berries.Count < 16 && b.GetBehavior<BlockBehaviorHarvestable>() != null && code.Contains("ripe") && !rt.Failed.Contains(pos.Key())) { rt.Berries.Add(pos.Copy()); break; }
                }
            }
        }

        // ======================= jobs =======================
        void AssignJob(ClanState clan, ClanRuntime rt, EntityBehaviorClansman m, int index)
        {
            var e = m.entity;
            var camp = new Vec3d(clan.X, clan.Y, clan.Z);
            if (m.IsYoung(NowDays, S.GrowUpDays))
            {
                if (e.Pos.XYZ.SquareDistanceTo(camp) > 100) m.Assign(ClanJob.Home);
                return;
            }

            var carried = m.Carried;
            if (carried != null)
            {
                if (FoodValue(carried) > 0) { m.Assign(ClanJob.Return); return; }
                if (carried.Block != null && TryPlanTarget(clan, rt, out var bp, out int idx)) { m.Assign(ClanJob.Build, bp, planIndex: idx); return; }
                // Nothing is thrown away: rubble goes to the spoil heap, everything else to the stockpile.
                m.Assign(IsRubble(carried) ? ClanJob.Haul : ClanJob.Return);
                return;
            }

            bool hungry = clan.Food < clan.Population * S.UpkeepPerMemberPerDay * 2;
            bool planOpen = TryPlanTarget(clan, rt, out _, out _, peek: true);
            bool gatherFood = hungry || !planOpen || index % 5 >= 2;
            if (!hungry && TryAssignMine(clan, rt, m, index)) return;

            if (gatherFood)
            {
                if (!m.IsFemale || rt.Berries.Count == 0)
                {
                    var prey = FindPrey(clan, rt, e);
                    if (prey != null) { m.Assign(ClanJob.Hunt, targetId: prey.EntityId); return; }
                }
                if (rt.Berries.Count > 0)
                {
                    var b = rt.Berries.OrderBy(p => p.DistanceSqTo(e.Pos.X, e.Pos.Y, e.Pos.Z)).First();
                    rt.Berries.Remove(b);
                    m.Assign(ClanJob.Forage, b);
                    return;
                }
            }
            if (planOpen && rt.Logs.Count > 0)
            {
                var log = rt.Logs.OrderBy(p => p.DistanceSqTo(e.Pos.X, e.Pos.Y, e.Pos.Z)).First();
                rt.Logs.Remove(log);
                m.Assign(ClanJob.Chop, log);
            }
        }

        Entity FindPrey(ClanState clan, ClanRuntime rt, Entity hunter)
        {
            if (NowMs - rt.LastAnimalScanMs > 10000)
            {
                rt.LastAnimalScanMs = NowMs;
                double r = ClanRules.TerritoryRadius(clan, S) + 24;
                rt.Animals = sapi.World.GetEntitiesAround(new Vec3d(clan.X, clan.Y, clan.Z), (float)r, 30,
                    a => a.Alive && Glob.MatchAny(Cfg.HuntableCodes, a.Code.ToString())).Select(a => a.EntityId).ToList();
                if (rt.Animals.Count == 0)
                {
                    // Living Wild (soft dependency) knows where herds live: hunt one that grazes within the clan's leash.
                    double leash = ClanRules.TerritoryRadius(clan, S) + S.LeashBeyondLand;
                    var herd = LivingWild.NearestHerd(sapi, clan.X, clan.Z, leash, Cfg.HuntableCodes);
                    if (herd != null)
                    {
                        var camp = new Vec3d(clan.X, clan.Y, clan.Z);
                        rt.Animals = sapi.World.GetEntitiesAround(herd.Value.pos, 16, 30,
                            a => a.Alive && Glob.MatchAny(Cfg.HuntableCodes, a.Code.ToString()) && a.Pos.SquareDistanceTo(camp) < leash * leash)
                            .Select(a => a.EntityId).ToList();
                    }
                }
            }
            Entity best = null; double bd = double.MaxValue;
            foreach (var id in rt.Animals)
            {
                var a = sapi.World.GetEntityById(id);
                if (a == null || !a.Alive) continue;
                double d = a.Pos.SquareDistanceTo(hunter.Pos);
                if (d < bd) { bd = d; best = a; }
            }
            return best;
        }

        List<PlanBlock> PlanOf(ClanState clan, ClanRuntime rt)
        {
            int popBucket = clan.Population / 10;
            if (rt.PlanForPop != popBucket)
            {
                rt.Plan = CampPlanner.Plan(clan.Population, ClanRules.TerritoryRadius(clan, S), S);
                rt.PlanForPop = popBucket;
            }
            return rt.Plan;
        }

        BlockPos PlanPos(ClanState clan, ClanRuntime rt, PlanBlock pb)
        {
            int x = (int)Math.Floor(clan.X) + pb.Dx, z = (int)Math.Floor(clan.Z) + pb.Dz;
            if (!rt.BaseY.TryGetValue((pb.Dx, pb.Dz), out int baseY))
            {
                var ba = sapi.World.BlockAccessor;
                int h = ba.GetRainMapHeightAt(x, z);
                if (h <= 0) return null;
                // Walk down past any logs we placed before, and past plants, to the ground.
                var p = new BlockPos(x, h, z, clan.Dimension);
                while (p.Y > 1)
                {
                    var b = ba.GetBlock(p);
                    if (b.Id == 0 || b.Replaceable >= 6000 || b.Code.Path.StartsWith("log-")) { p.Y--; continue; }
                    break;
                }
                baseY = p.Y + 1;
                rt.BaseY[(pb.Dx, pb.Dz)] = baseY;
            }
            return new BlockPos(x, baseY + pb.Dy, z, clan.Dimension);
        }

        bool TryPlanTarget(ClanState clan, ClanRuntime rt, out BlockPos pos, out int index, bool peek = false)
        {
            pos = null; index = -1;
            var plan = PlanOf(clan, rt);
            var ba = sapi.World.BlockAccessor;
            foreach (var k in rt.Reserved.Where(kv => NowMs > kv.Value).Select(kv => kv.Key).ToList()) rt.Reserved.Remove(k);
            for (int i = 0; i < plan.Count; i++)
            {
                if (rt.Reserved.ContainsKey(i)) continue;
                var p = PlanPos(clan, rt, plan[i]);
                if (p == null || rt.Failed.Contains(p.Key())) continue;
                var b = ba.GetBlock(p);
                if (b.Code.Path.StartsWith("log-")) continue;           // already built
                if (b.Id != 0 && b.Replaceable < 6000) continue;       // something solid is there; build around it
                // Only build on support: the block below must be solid or a log.
                var below = ba.GetBlock(p.DownCopy());
                if (below.Id == 0 || below.Replaceable >= 6000) continue;
                pos = p; index = i;
                if (!peek) rt.Reserved[i] = NowMs + 90000;
                return true;
            }
            return false;
        }

        double FoodValue(ItemStack s)
        {
            if (s == null) return 0;
            var n = s.Collectible.GetNutritionProperties(sapi.World, s, null);
            return n == null ? 0 : n.Satiety * s.StackSize;
        }

        bool TakeToken()
        {
            if (blockTokens < 1) return false;
            blockTokens -= 1;
            return true;
        }

        public void JobFailed(EntityBehaviorClansman m)
        {
            var clan = Get(m.ClanId);
            if (clan != null && m.WorkPos != null) Rt(clan).Failed.Add(m.WorkPos.Key());
            if (clan != null && m.PlanIndex >= 0) Rt(clan).Reserved.Remove(m.PlanIndex);
        }

        /// <summary>Moves the member towards a spot. True once within reach.</summary>
        bool Reach(EntityBehaviorClansman m, Vec3d target, double reach, float speed, bool pathfind = true)
        {
            var e = m.entity;
            double dx = e.Pos.X - target.X, dz = e.Pos.Z - target.Z, dy = e.Pos.Y - target.Y;
            if (dx * dx + dz * dz <= reach * reach && Math.Abs(dy) <= 3) return true;
            var dir = e.GetBehavior<EntityBehaviorDirected>();
            if (dir == null) return false;
            long now = sapi.World.ElapsedMilliseconds;
            bool straight = straightUntil.TryGetValue(e.EntityId, out var until) && now < until;
            if (dir.Failed)
            {
                dir.Clear();
                // The pathfinder gives up on long or broken ground (0.5.13 test: smiths stood 56 m from loose stones for good).
                // Before dropping the job, walk straight at it for 30 s the way an animal would: over steps, around nothing.
                if (pathfind && !straight) { straightUntil[e.EntityId] = now + 30000; straight = true; }
                else { straightUntil.Remove(e.EntityId); JobFailed(m); m.Finish(); return false; }
            }
            if (!dir.Active) dir.MoveTo(target, speed, (float)Math.Max(1, reach - 0.5), straight ? 30 : 45, vetoAttack: false, reason: m.Job.ToString().ToLowerInvariant(), pathfind: pathfind && !straight);
            return false;
        }

        readonly Dictionary<long, long> straightUntil = new();

        static Vec3d Center(BlockPos p) => new Vec3d(p.X + 0.5, p.Y, p.Z + 0.5);

        public void Work(EntityBehaviorClansman m, float dt, ref double accum)
        {
            var clan = Get(m.WorkClanId);
            if (clan == null) { m.Finish(); return; }
            var ba = sapi.World.BlockAccessor;
            var e = m.entity;
            var camp = new Vec3d(clan.X, clan.Y, clan.Z);
            float speed = Cfg.WorkSpeed;

            switch (m.Job)
            {
                case ClanJob.Mine:
                    WorkMine(m, clan, dt, ref accum);
                    return;

                case ClanJob.Escort:
                    WorkEscort(m, clan, dt);
                    return;

                case ClanJob.Haul:
                    WorkHaul(m, clan, dt, ref accum);
                    return;

                case ClanJob.Forge:
                    WorkForge(m, clan, dt);
                    return;

                case ClanJob.Parley:
                    WorkParley(m, clan, dt);
                    return;

                case ClanJob.Home:
                    if (Reach(m, camp, 6, speed)) m.Finish();
                    return;

                case ClanJob.Chop:
                {
                    var b = ba.GetBlock(m.WorkPos);
                    if (!Glob.MatchAny(Cfg.ChoppableLogs, b.Code.ToString())) { m.Finish(); return; }
                    if (!Reach(m, Center(m.WorkPos), 2.2, speed)) return;
                    Face(e, m.WorkPos);
                    accum += dt;
                    Swing(e);
                    if (accum < S.ChopSeconds || !TakeToken()) return;
                    var drops = b.GetDrops(sapi.World, m.WorkPos, null) ?? Array.Empty<ItemStack>();
                    ba.SetBlock(0, m.WorkPos);
                    ba.TriggerNeighbourBlockUpdate(m.WorkPos);
                    var keep = drops.FirstOrDefault(d => d?.Block != null);
                    foreach (var d in drops) if (d != null && d != keep) sapi.World.SpawnItemEntity(d, Center(m.WorkPos));
                    if (keep != null)
                    {
                        if (keep.StackSize > 1) { var extra = keep.Clone(); extra.StackSize -= 1; keep.StackSize = 1; sapi.World.SpawnItemEntity(extra, Center(m.WorkPos)); }
                        m.Carried = keep;
                    }
                    m.Finish();
                    return;
                }

                case ClanJob.Build:
                {
                    var carried = m.Carried;
                    if (carried?.Block == null) { m.Finish(); return; }
                    var b = ba.GetBlock(m.WorkPos);
                    if (b.Id != 0 && b.Replaceable < 6000) { JobFailed(m); m.Finish(); return; }
                    if (!Reach(m, Center(m.WorkPos), 2.8, speed)) return;
                    // Don't wall ourselves in: never place into a spot where an entity stands.
                    if (sapi.World.GetEntitiesAround(Center(m.WorkPos), 0.9f, 1.5f, x => x.Alive).Length > 0) return;
                    accum += dt;
                    Swing(e);
                    if (accum < S.PlaceSeconds || !TakeToken()) return;
                    ba.SetBlock(carried.Block.Id, m.WorkPos);
                    ba.TriggerNeighbourBlockUpdate(m.WorkPos);
                    m.Carried = null;
                    Rt(clan).Reserved.Remove(m.PlanIndex);
                    m.Finish();
                    return;
                }

                case ClanJob.Hunt:
                {
                    var prey = sapi.World.GetEntityById(m.TargetEntityId);
                    if (prey == null) { m.Finish(); return; }
                    if (!prey.Alive) { m.Assign(ClanJob.Butcher, targetId: prey.EntityId); return; }
                    if (prey.Pos.SquareDistanceTo(camp) > Math.Pow(ClanRules.TerritoryRadius(clan, S) + 48, 2)) { m.Finish(); return; }
                    if (!TaskTargets.InCombat(e))
                    {
                        TaskTargets.Alert(e, prey);
                        // Not close enough for its own AI to see it: walk towards it.
                        if (e.Pos.SquareDistanceTo(prey.Pos) > 144) Reach(m, prey.Pos.XYZ, 6, Cfg.RaidSpeed, pathfind: false);
                    }
                    return;
                }

                case ClanJob.Butcher:
                {
                    var carcass = sapi.World.GetEntityById(m.TargetEntityId);
                    if (carcass == null || carcass.Alive || carcass.WatchedAttributes.GetBool("harvested")) { m.Finish(); return; }
                    if (!Reach(m, carcass.Pos.XYZ, 1.8, speed)) return;
                    accum += dt;
                    Swing(e);
                    if (accum < 4) return;
                    Butcher(m, carcass);
                    m.Finish();
                    return;
                }

                case ClanJob.Forage:
                {
                    var b = ba.GetBlock(m.WorkPos);
                    var hb = b.GetBehavior<BlockBehaviorHarvestable>();
                    if (hb?.harvestedStacks == null) { m.Finish(); return; }
                    if (!Reach(m, Center(m.WorkPos), 2.0, speed)) return;
                    accum += dt;
                    if (accum < 2.5 || !TakeToken()) return;
                    ItemStack got = null;
                    foreach (var drop in hb.harvestedStacks)
                    {
                        var st = drop?.GetNextItemStack();
                        if (st == null) continue;
                        if (got == null && FoodValue(st) > 0) got = st;
                        else sapi.World.SpawnItemEntity(st, Center(m.WorkPos));
                    }
                    var after = HarvestedBlockCodeField?.GetValue(hb) is AssetLocation code ? sapi.World.GetBlock(code) : null;
                    ba.SetBlock(after?.Id ?? 0, m.WorkPos);
                    m.Carried = got;
                    m.Finish();
                    return;
                }

                case ClanJob.Return:
                {
                    var carried = m.Carried;
                    if (carried == null) { m.Finish(); return; }
                    // Finds go onto real piles at the camp stockpile; food is eaten at the totem.
                    if (FoodValue(carried) <= 0) { WorkStore(m, clan, dt, ref accum); return; }
                    if (!Reach(m, camp, 3, speed)) return;
                    clan.Food += FoodValue(carried);
                    m.Carried = null;
                    m.Finish();
                    return;
                }

                case ClanJob.Raid:
                {
                    if (m.TargetEntityId == -2) { WorkBattle(m, clan); return; }
                    if (m.TargetEntityId == -1)
                    {
                        if (clan.RaidTargetClan != -1) { m.Assign(ClanJob.Home); return; }
                        var orderFoe = sapi.World.GetNearestEntity(e.Pos.XYZ, 20, 8, x => x != e && x.Alive && !IsClansman(x) && IsEnemyOf(clan, x, raiding: true));
                        if (orderFoe != null) { TaskTargets.Alert(e, orderFoe); return; }
                        if (!TaskTargets.InCombat(e)) Reach(m, new Vec3d(clan.RaidX, e.Pos.Y, clan.RaidZ), 5, Cfg.RaidSpeed, pathfind: false);
                        return;
                    }
                    var target = Get((int)m.TargetEntityId);
                    if (target == null || clan.RaidTargetClan != target.Id) { m.Assign(ClanJob.Home); return; }
                    var foe = sapi.World.GetNearestEntity(e.Pos.XYZ, 20, 8, x => x != e && (x.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey) == target.Id || (IsEnemyOf(clan, x, raiding: true) && !IsClansman(x))) && x.Alive);
                    if (foe != null) { TaskTargets.Alert(e, foe); return; }
                    if (!TaskTargets.InCombat(e)) Reach(m, new Vec3d(target.X, target.Y, target.Z), 5, Cfg.RaidSpeed, pathfind: false);
                    return;
                }
            }
        }

        static void Face(Entity e, BlockPos p)
        {
            e.Pos.Yaw = (float)Math.Atan2(p.X + 0.5 - e.Pos.X, p.Z + 0.5 - e.Pos.Z);
        }

        static readonly AnimationMetaData SwingAnim = new AnimationMetaData { Code = "wyrmbond-work", Animation = "standattack", AnimationSpeed = 1f }.Init();

        static void Swing(Entity e)
        {
            var am = e.AnimManager;
            if (am != null && !am.IsAnimationActive(SwingAnim.Code)) am.StartAnimation(SwingAnim);
        }

        /// <summary>Takes what a carcass would give a player without knife skills: its harvestable drops. Keeps the food, leaves the rest.</summary>
        void Butcher(EntityBehaviorClansman m, Entity carcass)
        {
            var json = carcass.Properties.Server?.BehaviorsAsJsonObj?.FirstOrDefault(b => b["code"].AsString() == "harvestable");
            var drops = json?["drops"].AsObject<BlockDropItemStack[]>(null, carcass.Code.Domain);
            carcass.WatchedAttributes.SetBool("harvested", true);
            if (drops == null) return;
            ItemStack food = null;
            foreach (var d in drops)
            {
                if (d == null || d.Tool != null) continue;
                if (!d.Resolve(sapi.World, "wyrmbond butcher", carcass.Code)) continue;
                var st = d.GetNextItemStack();
                if (st == null || st.StackSize <= 0) continue;
                if (food == null && FoodValue(st) > 0) food = st;
                else sapi.World.SpawnItemEntity(st, carcass.Pos.XYZ);
            }
            m.Carried = food;
        }

        /// <summary>
        /// A clansman leaving the world: unloading with its chunk is fine (it comes back with it). Anything else that removes
        /// it without a death (another mod, a despawn timer) turns it into an off-screen member, so the clan neither loses it
        /// nor keeps a dead id, and the reason goes to the log.
        /// </summary>
        void OnEntityDespawn(Entity e, EntityDespawnData d)
        {
            int id = e.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey);
            if (id == 0) return;
            var reason = d?.Reason ?? EnumDespawnReason.Removed;
            if (reason is EnumDespawnReason.Unload or EnumDespawnReason.Death) return;
            var c = Get(id);
            if (c == null || !c.Bodied.Remove(e.EntityId)) return;
            if (!e.Alive)
            {
                // Expired by a timer the game still ran on it: a loss, not a member gone home.
                c.Died++;
                sapi.Logger.Warning("[wyrmbond] {0} of {1} was removed by the game ({2}) at {3:0} {4:0} {5:0}; counted as dead.", e.GetName(), c.Name, reason, e.Pos.X, e.Pos.Y, e.Pos.Z);
                return;
            }
            c.OffScreen++;
            sapi.Logger.Notification("[wyrmbond] {0} of {1} left the world ({2}) at {3:0} {4:0} {5:0}; kept as an off-screen member.", e.GetName(), c.Name, reason, e.Pos.X, e.Pos.Y, e.Pos.Z);
        }

        // ======================= deaths =======================
        void OnEntityDeath(Entity dead, DamageSource src)
        {
            if (!Cfg.EnableOrkClans) return;
            CaptiveDied(dead);
            OrderKill(dead, src?.GetCauseEntity());
            int deadClan = dead.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey);
            if (deadClan != 0)
            {
                var c = Get(deadClan);
                if (c != null && c.Bodied.Remove(dead.EntityId))
                {
                    c.Died++;
                    var by = src?.GetCauseEntity();
                    sapi.Logger.Notification("[wyrmbond] {0} of {1} died at {2:0} {3:0} {4:0}: {5} {6}{7}", dead.GetName(), c.Name, dead.Pos.X, dead.Pos.Y, dead.Pos.Z,
                        src?.Source.ToString() ?? "unknown", src?.Type.ToString() ?? "", by != null ? " by " + by.Code + " #" + by.EntityId : "");
                    ClanRules.Fought(c, NowDays, S);
                }
            }

            var killer = src?.GetCauseEntity();
            int killerClan = killer?.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey) ?? 0;
            if (killerClan == 0) return;
            var kc = Get(killerClan);
            if (kc == null) return;
            var km = killer.GetBehavior<EntityBehaviorClansman>();
            if (Glob.MatchAny(Cfg.HuntableCodes, dead.Code.ToString()))
            {
                if (km != null && m_CanCarry(km)) km.Assign(ClanJob.Butcher, targetId: dead.EntityId);
            }
            else
            {
                kc.Kills++;
                ClanRules.Fought(kc, NowDays, S);
                sapi.Logger.Notification("[wyrmbond] {0} of {1} killed {2} ({3} #{4}) at {5:0} {6:0} {7:0}", killer.GetName(), kc.Name, dead.GetName(), dead.Code, dead.EntityId, dead.Pos.X, dead.Pos.Y, dead.Pos.Z);
            }
        }

        static bool m_CanCarry(EntityBehaviorClansman m) => m.Carried == null && m.Job != ClanJob.Raid;

        // ======================= admin =======================
        public string Describe()
        {
            if (Clans.Count == 0) return "No ork clans yet.";
            var sb = new StringBuilder();
            foreach (var c in Clans)
            {
                var plan = Rt(c).Plan;
                sb.AppendLine($"#{c.Id} {c.Name}: {c.Bodied.Count} bodied + {c.OffScreen} off-screen, food {c.Food:0}, bloodlust {c.Bloodlust:0}, born {c.Born}, died {c.Died}, kills {c.Kills}, " +
                    $"land r={ClanRules.TerritoryRadius(c, S):0} at {c.X:0} {c.Y:0} {c.Z:0}" +
                    (c.AtWarWith != 0 ? $", at war with #{c.AtWarWith}" : "") + (c.RaidTargetClan > 0 ? $", raiding #{c.RaidTargetClan}" : c.RaidTargetClan == -1 ? $", raiding Holy Order land at {c.RaidX:0} {c.RaidZ:0}" : "") +
                    (c.ParentClan != 0 ? $", split from #{c.ParentClan}" : "") + DescribeStage2(c) + DescribeStage3(c) + "\n  " + OrderRelations.Describe(c.Order) + (Rt(c).BattlePhase > 0 ? $", in battle (phase {Rt(c).BattlePhase})" : "") + (Rt(c).EnvoyId != 0 ? $", envoy out (phase {Rt(c).EnvoyPhase})" : ""));
            }
            return sb.ToString();
        }

        public void Disband(ClanState c)
        {
            FreeAll(c);
            foreach (var id in c.Bodied)
            {
                var e = sapi.World.GetEntityById(id);
                if (e == null) continue;
                e.WatchedAttributes.RemoveAttribute(EntityBehaviorClansman.ClanKey);
                e.GetBehavior<EntityBehaviorClansman>()?.Finish();
            }
            Clans.Remove(c);
            runtime.Remove(c.Id);
        }
    }
}

namespace Wyrmbond.Mod.Systems
{
    static class BlockPosKey
    {
        public static long Key(this Vintagestory.API.MathTools.BlockPos p) =>
            ((long)(p.X & 0x3FFFFFF) << 38) | ((long)(p.Z & 0x3FFFFFF) << 12) | (long)(p.Y & 0xFFF);
    }
}
