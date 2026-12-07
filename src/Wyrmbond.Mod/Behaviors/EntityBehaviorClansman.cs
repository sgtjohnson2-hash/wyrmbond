using System;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using Wyrmbond.Mod.Systems;

namespace Wyrmbond.Mod.Behaviors
{
    public enum ClanJob { None, Chop, Build, Hunt, Butcher, Forage, Return, Raid, Guard, Home }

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
                entity.SidedProperties?.Behaviors?.RemoveAll(b => b.PropertyName() == "despawn"), "wyrmbond-clanpersist");
        }

        bool Veto(IAiTask task)
        {
            if (!InClan || WyrmbondSystem.Config?.EnableOrkClans != true) return true;
            var cfg = WyrmbondSystem.Config.Clans;
            // Young orks don't fight.
            if (IsYoung(entity.World.Calendar.TotalDays, cfg.GrowUpDays) && TaskTargets.IsTargeting(task)) return false;
            // Never fight clan kin, unless a split made them enemies (different clan id).
            var t = TaskTargets.Of(task);
            if (t != null && t.WatchedAttributes.GetInt(ClanKey) == ClanId) return false;
            // Working orks don't wander off.
            if (Job != ClanJob.None && TaskTargets.IsWander(task)) return false;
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
            if (entity.Api.Side != EnumAppSide.Server || !InClan || Job == ClanJob.None || !entity.Alive) return;
            tickAccum += dt;
            if (tickAccum < 0.25f) return;
            float step = tickAccum;
            tickAccum = 0;

            var sys = WyrmbondSystem.Instance?.Clans;
            if (sys == null || WyrmbondSystem.Config?.EnableOrkClans != true) { Finish(); return; }

            // Give up on a job that's taking far too long (blocked path, unreachable target).
            if (entity.World.ElapsedMilliseconds - JobStartMs > 120000) { sys.JobFailed(this); Finish(); return; }
            if (TaskTargets.InCombat(entity) && Job != ClanJob.Raid && Job != ClanJob.Hunt) return; // fight first, work later

            sys.Work(this, step, ref workAccum);
        }

        public override void OnEntityDeath(DamageSource damageSourceForDeath)
        {
            var carried = entity.Api.Side == EnumAppSide.Server ? Carried : null;
            if (carried != null) entity.World.SpawnItemEntity(carried, entity.Pos.XYZ);
            Carried = null;
            base.OnEntityDeath(damageSourceForDeath);
        }

        public override string PropertyName() => Code;
    }
}
