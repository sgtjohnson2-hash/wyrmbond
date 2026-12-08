using System;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using Wyrmbond.Mod.Systems;

namespace Wyrmbond.Mod.Behaviors
{
    public enum ClanJob { None, Chop, Build, Hunt, Butcher, Forage, Return, Raid, Guard, Home, Mine, Escort, Haul, Forge, Parley }

    /// <summary>
    /// Server-side, on Fantasy Creatures orks. Dormant until the ork belongs to a clan. Carries out one job at a time,
    /// for real: walk there, work for a while, change the block, carry the result. The clan system hands out jobs.
    /// </summary>
    public class EntityBehaviorClansman : EntityBehavior
    {
        public const string Code = "wyrmbond.clansman";
        public const string ClanKey = "wyrmbondClan";

        public ClanJob Job { get; private set; }
        public BlockPos WorkPos;
        public long TargetEntityId;
        public int PlanIndex = -1;
        public double JobStartMs;
        double workAccum;
        float tickAccum;
        bool hooked;
        bool persisted;

        public EntityBehaviorClansman(Entity entity) : base(entity) { }

        public int ClanId => entity.WatchedAttributes.GetInt(ClanKey);
        public bool InClan => ClanId != 0;
        /// <summary>Clan id this ork is held by as a collared slave, 0 if free.</summary>
        public int SlaveOf => int.TryParse(entity.WatchedAttributes.GetString(EntityBehaviorCaptive.CaptiveKey), out int id) ? id : 0;
        /// <summary>The clan this ork works for: its own, or the one holding it.</summary>
        public int WorkClanId => InClan ? ClanId : SlaveOf;
        public bool IsFemale => entity.WatchedAttributes.GetString("wyrmbondSex") == "f";
        public double BornDays => entity.WatchedAttributes.GetDouble("wyrmbondBornDays", -1000);
        public bool IsYoung(double nowDays, double growUpDays) => nowDays - BornDays < growUpDays;

        public ItemStack Carried
        {
            get
            {
                var s = entity.WatchedAttributes.GetItemstack("wyrmbondCarry");
                s?.ResolveBlockOrItem(entity.World);
                return s;
            }
            set
            {
                if (value == null) entity.WatchedAttributes.RemoveAttribute("wyrmbondCarry");
                else entity.WatchedAttributes.SetItemstack("wyrmbondCarry", value);
            }
        }

        public override void AfterInitialized(bool onFirstSpawn)
        {
            base.AfterInitialized(onFirstSpawn);
            if (entity.Api.Side != EnumAppSide.Server) return;
            var tm = entity.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager;
            if (tm != null && !hooked) { tm.OnShouldExecuteTask += Veto; hooked = true; }
            if (InClan) MakePersistent();
        }

        /// <summary>Clan orks don't despawn: they were born or recruited and belong to the world now.</summary>
        public void MakePersistent()
        {
            if (persisted || entity.Api.Side != EnumAppSide.Server) return;
            persisted = true;
            entity.Api.Event.EnqueueMainThreadTask(() =>
                Persist.Strip(entity, alsoGrow: false), "wyrmbond-clanpersist");
        }

        bool Veto(IAiTask task)
        {
            if (WyrmbondSystem.Config?.EnableOrkClans != true) return true;
            if (!InClan && SlaveOf != 0)
            {
                // Collared: no fighting, no wandering off from work.
                if (TaskTargets.IsTargeting(task)) return false;
                return !(Job != ClanJob.None && TaskTargets.IsWander(task));
            }
            if (!InClan) return true;
            var cfg = WyrmbondSystem.Config.Clans;
            // Young orks don't fight.
            if (IsYoung(entity.World.Calendar.TotalDays, cfg.GrowUpDays) && TaskTargets.IsTargeting(task)) return false;
            // Never fight clan kin, unless a split made them enemies (different clan id).
            var t = TaskTargets.Of(task);
            if (t != null && t.WatchedAttributes.GetInt(ClanKey) == ClanId) return false;
            // Holy Order men: only when the clan is at odds with the Order, on a raid or battle, or they trespass (0.5.19).
            // An envoy never starts a fight.
            if (t != null && TaskTargets.IsTargeting(task) && t.Code?.Domain == "holyorder" && t is not EntityPlayer)
            {
                if (Job == ClanJob.Parley) return false;
                var sys = WyrmbondSystem.Instance?.Clans;
                var clan = sys?.Get(ClanId);
                if (clan != null && !sys.IsEnemyOf(clan, t, raiding: Job == ClanJob.Raid)) return false;
            }
            // Working orks don't wander off.
            if (Job != ClanJob.None && TaskTargets.IsWander(task)) return false;
            // Smiths, miners and haulers don't run off after distant foes; they fight what comes close.
            if (Job is ClanJob.Forge or ClanJob.Mine or ClanJob.Haul && TaskTargets.IsAttack(task) && t != null && t.Pos.SquareDistanceTo(entity.Pos) > 12 * 12) return false;
            // Idle orks wander only inside their land.
            if (TaskTargets.IsWander(task))
            {
                var clan = WyrmbondSystem.Instance?.Clans?.Get(ClanId);
                if (clan != null)
                {
                    double r = Wyrmbond.Core.ClanRules.TerritoryRadius(clan, cfg);
                    double dx = entity.Pos.X - clan.X, dz = entity.Pos.Z - clan.Z;
                    if (dx * dx + dz * dz > r * r) return false;
                }
            }
            return true;
        }

        public void Assign(ClanJob job, BlockPos pos = null, long targetId = 0, int planIndex = -1)
        {
            Job = job;
            WorkPos = pos?.Copy();
            TargetEntityId = targetId;
            PlanIndex = planIndex;
            workAccum = 0;
            JobStartMs = entity.World.ElapsedMilliseconds;
        }

        public void Finish() => Assign(ClanJob.None);

        public bool Busy => Job != ClanJob.None;

        public override void OnGameTick(float dt)
        {
            if (entity.Api.Side != EnumAppSide.Server || WorkClanId == 0 || Job == ClanJob.None || !entity.Alive) return;
            tickAccum += dt;
            if (tickAccum < 0.25f) return;
            float step = tickAccum;
            tickAccum = 0;

            var sys = WyrmbondSystem.Instance?.Clans;
            if (sys == null || WyrmbondSystem.Config?.EnableOrkClans != true) { Finish(); return; }

            // Give up on a job that's taking far too long (blocked path, unreachable target).
            // Raids, battles and envoys run on the clan's own clock (ManageRaid / the Order dealings), not this one.
            if (entity.World.ElapsedMilliseconds - JobStartMs > (Job switch { ClanJob.Forge => 900000, ClanJob.Raid or ClanJob.Parley => 1800000, _ => 120000 })) { sys.JobFailed(this); Finish(); return; }
            // Fight first, work later, but only a fight that's right here: a seek task locked on something far off
            // (before 0.5.11) kept smiths "in combat" and idle for the whole job.
            var foe = TaskTargets.ActiveTarget(entity);
            if (foe != null && Job != ClanJob.Raid && Job != ClanJob.Hunt && Job != ClanJob.Escort && Job != ClanJob.Parley && foe.Pos.SquareDistanceTo(entity.Pos) < 10 * 10) return;

            sys.Work(this, step, ref workAccum);
        }

        public override void OnEntityDeath(DamageSource damageSourceForDeath)
        {
            if (entity.Api.Side == EnumAppSide.Server) Crafting.OrkPack.Of(entity).Spill();
            var carried = entity.Api.Side == EnumAppSide.Server ? Carried : null;
            if (carried != null) entity.World.SpawnItemEntity(carried, entity.Pos.XYZ);
            Carried = null;
            base.OnEntityDeath(damageSourceForDeath);
        }

        public override string PropertyName() => Code;
    }
}
