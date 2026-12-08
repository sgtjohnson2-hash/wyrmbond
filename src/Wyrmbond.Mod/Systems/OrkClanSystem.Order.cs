using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Wyrmbond.Core;
using Wyrmbond.Mod.Behaviors;
using Wyrmbond.Mod.Crafting;

namespace Wyrmbond.Mod.Systems
{
    /// <summary>
    /// Ork clans and the Holy Order (Bill 12-08: contact, trade or refusal, feuds, proper fights).
    ///
    /// Each clan keeps its own view of the Order (ClanState.Order): standing -100..100, blood owed, feud, trades.
    /// - Contact: the first time one of its orks comes within ContactRange of an Order man.
    /// - Envoys: a clan at peace with a surplus sends one ork with up to 4 of its most plentiful non-food goods (real items
    ///   fetched from its piles) to wait just outside Order land. The Order answers through "wyrmbond.answerEnvoy":
    ///   accept (the envoy drops its goods and picks up whatever the Order laid down within 5 blocks, then goes home),
    ///   refuse (it goes home with its goods), attack. No answer in EnvoyWaitMinutes counts as ignored.
    /// - Feuds: Order kills put blood on the account. At FeudAt standing or FeudAtBloodDebt the clan feuds: its orks attack
    ///   Order men on sight, it raids Order land more often, and it calls pitched battles. Killing Order men pays blood back;
    ///   a feud ends once nothing is owed and standing has climbed back over PeaceAbove.
    /// - Battles: every adult male the clan has loaded musters at a field outside the Order's border, then advances as a
    ///   wedge on the border and fights. It routs at RoutAtLosses of its warriors; it wins if the Order loses more.
    /// Nothing is free: envoys carry real items, battles are real fights by the game's own AI, deaths are real.
    /// </summary>
    public partial class OrkClanSystem
    {
        OrderRelationSettings OS => Cfg.OrderRelations;
        long lastOrderPublishMs;

        partial class ClanRuntime
        {
            public long LastContactScanMs;
            // envoy
            public long EnvoyId;
            public int EnvoyPhase;                // 1 fetch, 2 walk, 3 wait, 4 trade, 5 home
            public string EnvoyGlob;
            public int EnvoyQty;
            public double EnvoyX, EnvoyZ;
            public long EnvoyPhaseMs;
            public string EnvoyAnswer;
            public HashSet<long> EnvoyDrops = new();
            // battle
            public int BattlePhase;               // 1 muster, 2 advance, 3 engaged
            public List<long> BattleParty = new();
            public long BattlePhaseMs, BattleQuietSinceMs;
            public int BattleOrderKills;
            public double BattleFieldX, BattleFieldZ, BattleEdgeX, BattleEdgeZ;
        }

        void InitOrderHooks()
        {
            sapi.ObjectCache["wyrmbond.answerEnvoy"] = (Action<long, string>)AnswerEnvoy;
            sapi.ObjectCache["wyrmbond.orderDeclares"] = (Action<int, string>)OrderDeclares;
            sapi.ObjectCache["wyrmbond.job"] = (System.Func<long, string>)JobLabel;
            sapi.ObjectCache["wyrmbond.orderStanding"] = (System.Func<int, double>)(id => Get(id)?.Order.Standing ?? double.NaN);
        }

        static bool IsOrderMan(Entity e) => e != null && e.Code?.Domain == "holyorder" && e is not EntityPlayer;

        // ---------------- per tick ----------------
        void OrderTick(ClanState clan, ClanRuntime rt, List<Entity> members)
        {
            if (!OS.Enabled) return;
            var ties = clan.Order;
            if (!ties.Met && NowMs - rt.LastContactScanMs > 5000 && members.Count > 0)
            {
                rt.LastContactScanMs = NowMs;
                foreach (var e in members)
                {
                    var o = sapi.World.GetNearestEntity(e.Pos.XYZ, (float)OS.ContactRange, 8, IsOrderMan);
                    if (o == null) continue;
                    OrderRelations.Contact(ties, NowDays, OS);
                    sapi.Logger.Notification("[wyrmbond] {0} met the Holy Order: {1} saw {2} at {3:0} {4:0}", clan.Name, e.GetName(), o.GetName(), o.Pos.X, o.Pos.Z);
                    break;
                }
            }
            if (rt.EnvoyId != 0 && sapi.World.GetEntityById(rt.EnvoyId) is not { Alive: true }) EndEnvoy(clan, rt, null);
            if (rt.BattlePhase > 0) ManageBattle(clan, rt);
            if (NowMs - lastOrderPublishMs > 5000) { lastOrderPublishMs = NowMs; PublishOrderState(); }
        }

        // ---------------- per day ----------------
        /// <summary>True when the clan did something about the Order today (so it doesn't also go raiding kin).</summary>
        bool OrderDay(ClanState clan, double days)
        {
            if (!OS.Enabled) return false;
            var t = clan.Order;
            bool wasFeud = t.Feud;
            OrderRelations.Day(t, days, clan.Bloodlust, NowDays, OS);
            if (t.Feud != wasFeud) sapi.Logger.Notification("[wyrmbond] {0} {1} with the Holy Order ({2})", clan.Name, t.Feud ? "starts a blood feud" : "ends its feud", t.LastReason);
            if (!t.Met || clan.RaidTargetClan != 0 || !CampLoaded(clan)) return false;
            var realm = NearestOrderRealm(clan);
            if (realm == null) return false;
            var rt = Rt(clan);
            var adults = LoadedMembers(clan).Select(e => e.GetBehavior<EntityBehaviorClansman>()).Where(m => m != null && !m.IsYoung(NowDays, S.GrowUpDays)).ToList();
            int warriors = adults.Count(m => !m.IsFemale);
            string surplus = Surplus(clan);
            switch (OrderRelations.Decide(t, warriors, surplus != null && rt.EnvoyId == 0, NowDays, rng.NextDouble(), OS))
            {
                case OrderIntent.Battle: return StartBattle(clan, rt, realm, adults);
                case OrderIntent.Raid: StartOrderRaid(clan, realm); return clan.RaidTargetClan != 0;
                case OrderIntent.Envoy: return StartEnvoy(clan, rt, realm, adults, surplus);
            }
            return false;
        }

        string Surplus(ClanState clan)
        {
            var best = clan.Stock.Where(kv => kv.Value >= OS.SurplusToTrade && !IsFoodCode(kv.Key)).OrderByDescending(kv => kv.Value).FirstOrDefault();
            return best.Key;
        }

        bool IsFoodCode(string code)
        {
            var c = code.Contains(':') ? code : "game:" + code;
            var coll = (CollectibleObject)sapi.World.GetItem(new AssetLocation(c)) ?? sapi.World.GetBlock(new AssetLocation(c));
            return coll?.NutritionProps != null;
        }

        static (double x, double z) EdgePoint(ClanState clan, double[] realm, double outBy)
        {
            double ang = Math.Atan2(clan.Z - realm[1], clan.X - realm[0]);
            double r = realm[2] + outBy;
            return (realm[0] + Math.Cos(ang) * r, realm[1] + Math.Sin(ang) * r);
        }

        // ---------------- envoys ----------------
        bool StartEnvoy(ClanState clan, ClanRuntime rt, double[] realm, List<EntityBehaviorClansman> adults, string goods)
        {
            var envoy = adults.Where(m => m.Job is ClanJob.None or ClanJob.Chop or ClanJob.Forage or ClanJob.Haul).OrderBy(_ => rng.Next()).FirstOrDefault();
            if (envoy == null) return false;
            var (x, z) = EdgePoint(clan, realm, 6);
            rt.EnvoyId = envoy.entity.EntityId;
            rt.EnvoyPhase = 1; rt.EnvoyGlob = goods.Contains(':') ? goods : "game:" + goods;
            rt.EnvoyQty = Math.Min(4, clan.Stock[goods]);
            rt.EnvoyX = x; rt.EnvoyZ = z; rt.EnvoyPhaseMs = NowMs; rt.EnvoyAnswer = null; rt.EnvoyDrops.Clear();
            clan.Order.LastEnvoyDays = NowDays;
            envoy.Assign(ClanJob.Parley);
            sapi.Logger.Notification("[wyrmbond] {0} sends {1} to the Holy Order with {2} {3} to trade", clan.Name, envoy.entity.GetName(), rt.EnvoyQty, goods);
            return true;
        }

        void AnswerEnvoy(long envoyId, string answer)
        {
            foreach (var clan in Clans)
            {
                var rt = Rt(clan);
                if (rt.EnvoyId != envoyId || rt.EnvoyPhase is not (2 or 3)) continue;
                rt.EnvoyAnswer = answer;
                sapi.Logger.Notification("[wyrmbond] The Holy Order answers {0}'s envoy: {1}", clan.Name, answer);
                return;
            }
        }

        void WorkParley(EntityBehaviorClansman m, ClanState clan, float dt)
        {
            var rt = Rt(clan);
            if (rt.EnvoyId != m.entity.EntityId) { m.Assign(ClanJob.Home); return; }
            var pack = OrkPack.Of(m.entity);
            switch (rt.EnvoyPhase)
            {
                case 1:
                {
                    var f = Fetch(m, clan, rt.EnvoyGlob, rt.EnvoyQty);
                    if (f == false) { EndEnvoy(clan, rt, null); m.Finish(); return; }
                    if (f == true) { rt.EnvoyPhase = 2; rt.EnvoyPhaseMs = NowMs; }
                    return;
                }
                case 2:
                {
                    if (rt.EnvoyAnswer == "attack") { Phase(rt, 5); return; }
                    if (!Reach(m, new Vec3d(rt.EnvoyX, m.entity.Pos.Y, rt.EnvoyZ), 3, Cfg.WorkSpeed)) return;
                    Phase(rt, 3);
                    sapi.Logger.Notification("[wyrmbond] {0}'s envoy waits at the Holy Order's border ({1:0} {2:0})", clan.Name, rt.EnvoyX, rt.EnvoyZ);
                    return;
                }
                case 3:
                {
                    var a = rt.EnvoyAnswer;
                    if (a == null && NowMs - rt.EnvoyPhaseMs < OS.EnvoyWaitMinutes * 60000) return;
                    OrderRelations.EnvoyAnswered(clan.Order, a, NowDays, OS);
                    if (a == "accept")
                    {
                        foreach (var st in pack.Take(rt.EnvoyGlob, rt.EnvoyQty))
                        {
                            var ie = sapi.World.SpawnItemEntity(st, m.entity.Pos.XYZ.AddCopy(0, 0.3, 0));
                            if (ie != null) rt.EnvoyDrops.Add(ie.EntityId);
                        }
                        pack.Save();
                        Phase(rt, 4);
                    }
                    else Phase(rt, 5);
                    return;
                }
                case 4:
                {
                    // Pick up what the Order laid down (anything on the ground here that isn't what we brought).
                    foreach (var ie in sapi.World.GetEntitiesAround(m.entity.Pos.XYZ, 5, 3, e => e is EntityItem && e.Alive && !rt.EnvoyDrops.Contains(e.EntityId)).Cast<EntityItem>())
                    {
                        if (ie.Itemstack == null || pack.FreeSlots == 0) continue;
                        string code = ie.Itemstack.Collectible.Code.ToString();
                        int n = ie.Itemstack.StackSize;
                        var left = pack.Give(ie.Itemstack.Clone());
                        if (left != null && left.StackSize == n) continue;
                        if (left == null) ie.Die(EnumDespawnReason.PickedUp); else ie.Itemstack.StackSize = left.StackSize;
                        sapi.Logger.Notification("[wyrmbond] {0}'s envoy takes {1} {2} from the Holy Order", clan.Name, n - (left?.StackSize ?? 0), code);
                    }
                    pack.Save();
                    if (NowMs - rt.EnvoyPhaseMs > 20000) Phase(rt, 5);
                    return;
                }
                case 5:
                {
                    if (!Reach(m, new Vec3d(clan.X, clan.Y, clan.Z), 4, rt.EnvoyAnswer == "attack" ? Cfg.RaidSpeed : Cfg.WorkSpeed, pathfind: false)) return;
                    StorePack(m, clan, dt, finishWhenEmpty: false);
                    if (!pack.Slots.Any(s => !s.Empty && Piles.CanPile(s.Itemstack))) { EndEnvoy(clan, rt, "home"); m.Finish(); }
                    return;
                }
            }
        }

        void Phase(ClanRuntime rt, int p) { rt.EnvoyPhase = p; rt.EnvoyPhaseMs = NowMs; }

        void EndEnvoy(ClanState clan, ClanRuntime rt, string why)
        {
            if (rt.EnvoyId == 0) return;
            // Killed before an answer came: the Order is taken to have attacked it only if it died to an Order man (see OrderKill).
            if (why == null && rt.EnvoyPhase is 2 or 3 && rt.EnvoyAnswer == null) sapi.Logger.Notification("[wyrmbond] {0}'s envoy never came back", clan.Name);
            rt.EnvoyId = 0; rt.EnvoyPhase = 0; rt.EnvoyAnswer = null;
        }

        // ---------------- battles ----------------
        bool StartBattle(ClanState clan, ClanRuntime rt, double[] realm, List<EntityBehaviorClansman> adults)
        {
            var party = adults.Where(m => !m.IsFemale && m.Job != ClanJob.Escort).ToList();
            if (party.Count < OS.BattleMinWarriors) return false;
            (rt.BattleFieldX, rt.BattleFieldZ) = EdgePoint(clan, realm, 30);
            (rt.BattleEdgeX, rt.BattleEdgeZ) = EdgePoint(clan, realm, -12);
            rt.BattleParty = party.Select(m => m.entity.EntityId).ToList();
            rt.BattlePhase = 1; rt.BattlePhaseMs = NowMs; rt.BattleOrderKills = 0; rt.BattleQuietSinceMs = 0;
            clan.RaidTargetClan = -2; clan.RaidX = rt.BattleFieldX; clan.RaidZ = rt.BattleFieldZ;
            clan.Order.LastBattleDays = NowDays; clan.Order.Battles++;
            foreach (var m in party) m.Assign(ClanJob.Raid, targetId: -2);
            sapi.Logger.Notification("[wyrmbond] {0} musters {1} warriors at {2:0} {3:0} for battle with the Holy Order", clan.Name, party.Count, rt.BattleFieldX, rt.BattleFieldZ);
            return true;
        }

        List<Entity> BattleAlive(ClanRuntime rt) => rt.BattleParty.Select(id => sapi.World.GetEntityById(id)).Where(e => e != null && e.Alive && e.GetBehavior<EntityBehaviorClansman>()?.Job == ClanJob.Raid).ToList();

        void ManageBattle(ClanState clan, ClanRuntime rt)
        {
            var alive = BattleAlive(rt);
            int start = rt.BattleParty.Count, lost = start - rt.BattleParty.Count(id => sapi.World.GetEntityById(id) is { Alive: true });
            double inPhase = (NowMs - rt.BattlePhaseMs) / 60000.0;
            if (alive.Count == 0) { EndBattle(clan, rt, alive, "nobody left standing", won: false); return; }
            if (rt.BattlePhase >= 2 && lost >= start * OS.RoutAtLosses) { EndBattle(clan, rt, alive, $"routed after losing {lost} of {start}", won: false); return; }
            switch (rt.BattlePhase)
            {
                case 1:
                {
                    int there = alive.Count(e => Math.Abs(e.Pos.X - rt.BattleFieldX) < 14 && Math.Abs(e.Pos.Z - rt.BattleFieldZ) < 14);
                    if (there >= alive.Count * 0.8 || inPhase > OS.MusterMinutes)
                    {
                        rt.BattlePhase = 2; rt.BattlePhaseMs = NowMs; clan.RaidX = rt.BattleEdgeX; clan.RaidZ = rt.BattleEdgeZ;
                        sapi.Logger.Notification("[wyrmbond] {0}'s warband ({1}) advances on the Holy Order", clan.Name, alive.Count);
                    }
                    return;
                }
                case 2:
                {
                    var lead = alive[0];
                    bool contact = sapi.World.GetNearestEntity(lead.Pos.XYZ, 24, 8, IsOrderMan) != null;
                    bool arrived = Math.Abs(lead.Pos.X - rt.BattleEdgeX) < 8 && Math.Abs(lead.Pos.Z - rt.BattleEdgeZ) < 8;
                    if (contact || arrived || inPhase > OS.AdvanceMinutes)
                    {
                        rt.BattlePhase = 3; rt.BattlePhaseMs = NowMs;
                        sapi.Logger.Notification("[wyrmbond] {0}'s warband {1}", clan.Name, contact ? "clashes with the Holy Order" : "reaches the Order's land and looks for a fight");
                    }
                    return;
                }
                case 3:
                {
                    bool foes = alive.Any(e => sapi.World.GetNearestEntity(e.Pos.XYZ, 32, 8, IsOrderMan) != null);
                    if (foes) rt.BattleQuietSinceMs = 0;
                    else if (rt.BattleQuietSinceMs == 0) rt.BattleQuietSinceMs = NowMs;
                    bool quiet = rt.BattleQuietSinceMs != 0 && NowMs - rt.BattleQuietSinceMs > 60000;
                    if (quiet || inPhase > OS.BattleMinutes)
                        EndBattle(clan, rt, alive, $"the field is {(quiet ? "quiet" : "spent")}: {rt.BattleOrderKills} of theirs fell, {lost} of ours", won: rt.BattleOrderKills > lost);
                    return;
                }
            }
        }

        void EndBattle(ClanState clan, ClanRuntime rt, List<Entity> alive, string why, bool won)
        {
            if (won) clan.Order.BattlesWon++; else clan.Order.BattlesLost++;
            sapi.Logger.Notification("[wyrmbond] {0}'s battle with the Holy Order ends, {1}: {2}", clan.Name, won ? "won" : "lost", why);
            foreach (var e in alive) e.GetBehavior<EntityBehaviorClansman>()?.Assign(ClanJob.Home);
            rt.BattlePhase = 0; rt.BattleParty.Clear();
            clan.RaidTargetClan = 0;
            ClanRules.Fought(clan, NowDays, S);
        }

        /// <summary>Where a warrior stands in the wedge: the point of it on the target, ranks widening behind.</summary>
        Vec3d WedgeSpot(ClanState clan, ClanRuntime rt, Entity e)
        {
            int i = Math.Max(0, rt.BattleParty.IndexOf(e.EntityId));
            int row = 0, before = 0;
            while (before + row + 1 <= i) { before += row + 1; row++; }
            int col = i - before;
            double ang = Math.Atan2(clan.RaidZ - clan.Z, clan.RaidX - clan.X);
            double back = row * 2.0, side = (col - row / 2.0) * 2.0;
            double x = clan.RaidX - Math.Cos(ang) * back - Math.Sin(ang) * side;
            double z = clan.RaidZ - Math.Sin(ang) * back + Math.Cos(ang) * side;
            return new Vec3d(x, e.Pos.Y, z);
        }

        void WorkBattle(EntityBehaviorClansman m, ClanState clan)
        {
            var rt = Rt(clan);
            if (clan.RaidTargetClan != -2 || rt.BattlePhase == 0) { m.Assign(ClanJob.Home); return; }
            var e = m.entity;
            if (rt.BattlePhase == 3)
            {
                var foe = sapi.World.GetNearestEntity(e.Pos.XYZ, 24, 8, x => x != e && x.Alive && !IsClansman(x) && (IsOrderMan(x) || IsEnemyOf(clan, x, raiding: true)));
                if (foe != null) { TaskTargets.Alert(e, foe); return; }
            }
            if (!TaskTargets.InCombat(e)) Reach(m, WedgeSpot(clan, rt, e), 2, rt.BattlePhase == 1 ? Cfg.WorkSpeed : Cfg.RaidSpeed, pathfind: false);
        }

        // ---------------- kills and declarations ----------------
        void OrderKill(Entity dead, Entity killer)
        {
            if (!OS.Enabled || dead == null || killer == null) return;
            int deadClan = dead.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey);
            if (deadClan > 0 && IsOrderMan(killer) && Get(deadClan) is ClanState c)
            {
                OrderRelations.OrkKilledByOrder(c.Order, NowDays, OS);
                var rt = Rt(c);
                if (rt.EnvoyId == dead.EntityId && rt.EnvoyAnswer == null) { OrderRelations.EnvoyAnswered(c.Order, "attack", NowDays, OS); sapi.Logger.Notification("[wyrmbond] The Holy Order killed {0}'s envoy", c.Name); }
                return;
            }
            int killerClan = killer.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey);
            if (killerClan > 0 && IsOrderMan(dead) && Get(killerClan) is ClanState kc)
            {
                OrderRelations.OrderKilledByOrk(kc.Order, NowDays, OS);
                var rt = Rt(kc);
                if (rt.BattlePhase > 0) rt.BattleOrderKills++;
            }
        }

        void OrderDeclares(int clanId, string stance)
        {
            var c = Get(clanId);
            if (c == null) return;
            OrderRelations.OrderDeclares(c.Order, stance, NowDays, OS);
            sapi.Logger.Notification("[wyrmbond] The Holy Order declares {0} to {1}; {2}", stance, c.Name, OrderRelations.Describe(c.Order));
        }

        /// <summary>Who orks treat as a foe among Order men outside a raid: only when they're hostile, or trespassing on the land.</summary>
        bool OrderManIsFoe(ClanState clan, Entity e)
        {
            if (!OS.Enabled) return true;
            if (OrderRelations.Hostile(clan.Order, OS)) return true;
            double r = ClanRules.TerritoryRadius(clan, S);
            double dx = e.Pos.X - clan.X, dz = e.Pos.Z - clan.Z;
            return dx * dx + dz * dz <= r * r;
        }

        /// <summary>A short label for what a clansman is doing (for overlays). null if the entity isn't a loaded clansman.</summary>
        string JobLabel(long entityId)
        {
            var e = sapi.World.GetEntityById(entityId);
            var m = e?.GetBehavior<EntityBehaviorClansman>();
            if (m == null) return null;
            if (m.ClanId == 0 && m.SlaveOf == 0) return null;
            string label = m.Job switch
            {
                ClanJob.Chop => "Woodcutter",
                ClanJob.Build => "Builder",
                ClanJob.Hunt => "Hunting",
                ClanJob.Butcher => "Butchering",
                ClanJob.Forage => "Foraging",
                ClanJob.Return => "Carrying home",
                ClanJob.Raid => m.TargetEntityId == -2 ? "Battle with the Order" : m.TargetEntityId == -1 ? "Raiding the Order" : "Raiding a clan",
                ClanJob.Guard => "Guarding",
                ClanJob.Home => "Going home",
                ClanJob.Mine => "Miner",
                ClanJob.Escort => "Leading a captive",
                ClanJob.Haul => "Hauling",
                ClanJob.Forge => "Smith",
                ClanJob.Parley => "Envoy to the Order",
                _ => m.IsYoung(NowDays, S.GrowUpDays) ? "Child" : "Idle",
            };
            return m.ClanId == 0 ? "Captive, " + label.ToLowerInvariant() : label;
        }

        void PublishOrderState()
        {
            var clans = new List<object[]>();
            var envoys = new List<object[]>();
            var musters = new List<double[]>();
            foreach (var c in Clans)
            {
                var t = c.Order;
                clans.Add(new object[] { c.Id, c.Name, c.X, c.Z, ClanRules.TerritoryRadius(c, S), c.Population, t.Standing, t.Feud, t.BloodDebt, t.Met, c.Y });
                var rt = Rt(c);
                if (rt.EnvoyId != 0 && sapi.World.GetEntityById(rt.EnvoyId) is Entity env)
                    envoys.Add(new object[] { c.Id, rt.EnvoyId, env.Pos.X, env.Pos.Z, rt.EnvoyPhase, rt.EnvoyGlob, rt.EnvoyQty });
                if (rt.BattlePhase > 0)
                    musters.Add(new double[] { c.RaidX, c.RaidZ, c.Id, BattleAlive(rt).Count, rt.BattlePhase, rt.BattleEdgeX, rt.BattleEdgeZ });
            }
            sapi.ObjectCache["wyrmbond.clans"] = clans;
            sapi.ObjectCache["wyrmbond.envoys"] = envoys;
            sapi.ObjectCache["wyrmbond.musters"] = musters;
        }
    }
}
