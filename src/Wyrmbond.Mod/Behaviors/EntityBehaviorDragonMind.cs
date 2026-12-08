using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Wyrmbond.Core;

namespace Wyrmbond.Mod.Behaviors
{
    /// <summary>
    /// A dragon's own mind, on every dragon (both sides; the client only scales the young).
    /// It has a name and sex, remembers who hurt it, who paid it and who stole from it, warns strangers before it attacks,
    /// leaves people it respects alone, hunts people it hates, talks in local chat, gathers a hoard of real valuables near
    /// its nest, takes a mate, lays eggs when it has eaten well, and its young grow up over days.
    /// Nothing is created from nothing: hoards are items that were lying in the world or given to it, eggs need food the
    /// dragon hunted (or its owner fed it), and young are smaller and weaker, never stronger.
    /// </summary>
    public partial class EntityBehaviorDragonMind : EntityBehavior
    {
        public const string Code = "wyrmbond.mind";
        public const string WatchKey = "wyrmbondMind";
        public const string YoungKey = "wyrmbondYoung";
        const string PrivKey = "wyrmbondMindJson";
        const string HoardKey = "wyrmbondHoard";

        public DragonMindState Mind = new();
        ICoreServerAPI sapi;
        ICoreClientAPI capi;
        float slowAccum, speechAccum, hoardAccum, sizeAccum;
        bool persistentDone, hookedTasks, dirty;
        readonly Dictionary<string, long> lastSpokeMs = new();
        readonly Dictionary<string, long> warnedAtMs = new();
        readonly Dictionary<string, long> hurtByMs = new();
        long hoardTargetId;
        double appliedSize = -1;

        public EntityBehaviorDragonMind(Entity entity) : base(entity) { }

        static WyrmbondConfig Cfg => WyrmbondSystem.Config ?? new WyrmbondConfig();
        static DragonSettings D => Cfg.Dragons;

        // ---------------- public view ----------------
        public string Name => Mind.Name ?? entity.GetName();
        public string Sex => Mind.Sex;
        public string Kind => DragonRules.KindOf(entity.Code.ToString());
        public bool IsYoung => entity.WatchedAttributes.HasAttribute(YoungKey);
        public double Age
        {
            get
            {
                var y = entity.WatchedAttributes.GetTreeAttribute(YoungKey);
                if (y == null) return 1;
                return DragonRules.Age(y.GetDouble("born"), entity.World.Calendar.TotalDays, y.GetDouble("growDays", D.GrowUpDays));
            }
        }
        public long ParentId => entity.WatchedAttributes.GetTreeAttribute(YoungKey)?.GetLong("mother") ?? 0;
        public string ImprintUid => entity.WatchedAttributes.GetTreeAttribute(YoungKey)?.GetString("imprint");
        public bool Bonded => entity.WatchedAttributes.GetBool("wyrmbondTamed");
        public string OwnerUid => entity.WatchedAttributes.GetString("wyrmbondOwnerUid");
        public int HoardCount => entity.Attributes.GetTreeAttribute(HoardKey)?.Count ?? 0;

        public Vec3d Nest
        {
            get
            {
                var lair = entity.WatchedAttributes.GetTreeAttribute("wyrmbondLair");
                if (lair != null) return new Vec3d(lair.GetDouble("x"), lair.GetDouble("y"), lair.GetDouble("z"));
                return Mind.HasNest ? new Vec3d(Mind.NestX, Mind.NestY, Mind.NestZ) : null;
            }
        }

        public static string KeyOf(Entity e) => e is EntityPlayer p ? p.PlayerUID : e == null ? null : "e:" + e.EntityId;

        // ---------------- lifecycle ----------------
        public override void Initialize(EntityProperties properties, JsonObject attributes)
        {
            base.Initialize(properties, attributes);
            sapi = entity.Api as ICoreServerAPI;
            capi = entity.Api as ICoreClientAPI;
            if (sapi != null) Load();
            entity.WatchedAttributes.RegisterModifiedListener(YoungKey, () => ApplySize(force: true));
        }

        public override void AfterInitialized(bool onFirstSpawn)
        {
            base.AfterInitialized(onFirstSpawn);
            ApplySize(force: true);
            if (sapi == null) return;

            if (Mind.Name == null)
            {
                var r = new Random((int)(entity.EntityId * 7919 + entity.World.Rand.Next()));
                Mind.Sex = r.NextDouble() < 0.5 ? "f" : "m";
                Mind.Name = DragonNames.Make(r.Next() ^ entity.EntityId, r.NextDouble() < 0.35);
                dirty = true;
                Save();
            }
            var tm = entity.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager;
            if (tm != null && !hookedTasks)
            {
                tm.OnShouldExecuteTask += ShouldExecuteTask;
                hookedTasks = true;
            }
            WyrmbondSystem.Instance?.Dragons?.OnMindLoaded(this);
            if (IsSomebody()) MakePersistent();
        }

        /// <summary>A dragon with a mate, nest, young, hoard or people it remembers must not despawn or swap into its flying form.</summary>
        bool IsSomebody() => Mind.MateId != 0 || Mind.HasNest || IsYoung || Mind.Opinions.Count > 0 || HoardCount > 0;

        public void MakePersistent()
        {
            if (sapi == null || persistentDone) return;
            persistentDone = true;
            sapi.Event.EnqueueMainThreadTask(() =>
            {
                Persist.Strip(entity, alsoGrow: true);
            }, "wyrmbond-persist-mind");
        }

        void Load()
        {
            string json = entity.Attributes.GetString(PrivKey);
            if (json != null)
            {
                try { Mind = JsonConvert.DeserializeObject<DragonMindState>(json) ?? new(); }
                catch { Mind = new(); }
            }
            var w = entity.WatchedAttributes.GetTreeAttribute(WatchKey);
            if (w != null)
            {
                Mind.Name ??= w.GetString("name");
                Mind.Sex ??= w.GetString("sex");
            }
        }

        public void Save()
        {
            if (sapi == null) return;
            entity.Attributes.SetString(PrivKey, JsonConvert.SerializeObject(Mind));
            var w = entity.WatchedAttributes.GetTreeAttribute(WatchKey);
            bool changed = w == null || w.GetString("name") != Mind.Name || w.GetString("sex") != Mind.Sex || w.GetLong("mate") != Mind.MateId || w.GetString("mateName") != Mind.MateName;
            if (changed)
            {
                w = new TreeAttribute();
                w.SetString("name", Mind.Name ?? "");
                w.SetString("sex", Mind.Sex ?? "");
                w.SetLong("mate", Mind.MateId);
                if (Mind.MateName != null) w.SetString("mateName", Mind.MateName);
                entity.WatchedAttributes[WatchKey] = w;
                entity.WatchedAttributes.MarkPathDirty(WatchKey);
            }
            dirty = false;
            if (IsSomebody()) MakePersistent();
        }

        // ---------------- growing up (both sides) ----------------
        void ApplySize(bool force)
        {
            // Adults (and corpses) are never touched, unless they were young a moment ago.
            if (!IsYoung && (appliedSize < 0 || appliedSize >= 1)) { appliedSize = 1; return; }
            if (!entity.Alive) return;
            double s = IsYoung ? DragonRules.SizeAt(Age, D) : 1;
            if (!force && Math.Abs(s - appliedSize) < 0.01) return;
            appliedSize = s;

            var type = entity.World.GetEntityType(entity.Code);
            if (type == null) return;
            var box = type.CollisionBoxSize ?? new Vec2f(2, 3);
            var sel = type.SelectionBoxSize ?? box;
            entity.SetCollisionBox((float)(box.X * s), (float)(box.Y * s));
            entity.SetSelectionBox((float)(sel.X * s), (float)(sel.Y * s));

            if (capi != null)
            {
                // Entity properties are a per-entity copy (vanilla baby animals grow this way). If they ever aren't, don't touch them.
                if (!ReferenceEquals(entity.Properties, type) && !ReferenceEquals(entity.Properties.Client, type.Client))
                    entity.Properties.Client.Size = (float)(type.Client.Size * s);
            }
            else
            {
                var health = entity.GetBehavior<EntityBehaviorHealth>();
                if (health != null)
                {
                    float cut = s >= 1 ? 0 : -(float)(health.BaseMaxHealth * (1 - s));
                    health.SetMaxHealthModifiers("wyrmbondYoung", cut);
                    if (health.Health > health.MaxHealth) health.Health = health.MaxHealth;
                }
            }
        }

        /// <summary>Starts this dragon as a hatchling. Called on the server right after it is spawned from an egg.</summary>
        public void BeginYouth(long motherId, long fatherId, string imprintUid, double nowDays)
        {
            var y = new TreeAttribute();
            y.SetDouble("born", nowDays);
            y.SetDouble("growDays", D.GrowUpDays);
            y.SetLong("mother", motherId);
            y.SetLong("father", fatherId);
            if (imprintUid != null) y.SetString("imprint", imprintUid);
            entity.WatchedAttributes[YoungKey] = y;
            Mind.MotherId = motherId;
            Mind.FatherId = fatherId;
            if (imprintUid != null) DragonRules.Change(Mind, imprintUid, 100, D);
            Save();
            entity.WatchedAttributes.MarkPathDirty(YoungKey);
            ApplySize(force: true);
            var health = entity.GetBehavior<EntityBehaviorHealth>();
            if (health != null) health.Health = health.MaxHealth;
            MakePersistent();
        }

        // ---------------- memory ----------------
        public double OpinionOf(string key) => DragonRules.OpinionOf(Mind, key);

        public Attitude AttitudeTo(Entity e)
        {
            string key = KeyOf(e);
            bool bonded = Bonded && e is EntityPlayer p && p.PlayerUID == OwnerUid;
            bonded |= IsYoung && e is EntityPlayer p2 && p2.PlayerUID == ImprintUid;
            return DragonRules.AttitudeOf(OpinionOf(key), bonded, D);
        }

        public void ChangeOpinion(string key, double delta)
        {
            if (key == null || delta == 0) return;
            DragonRules.Change(Mind, key, delta, D);
            dirty = true;
        }

        public override void OnEntityReceiveDamage(DamageSource damageSource, ref float damage)
        {
            if (sapi == null || damage <= 0) return;
            var attacker = damageSource.GetCauseEntity();
            if (attacker == null || attacker == entity) return;
            string key = KeyOf(attacker);
            hurtByMs[key] = entity.World.ElapsedMilliseconds;
            NoteAttacker(attacker);
            DragonRules.Hurt(Mind, key, damage, D.OpinionPerDamage, D);
            // An ork's blow counts against its whole clan: neighbours that pick a fight lose the peace.
            int clanId = attacker.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey);
            if (clanId > 0)
            {
                hurtByMs["clan:" + clanId] = entity.World.ElapsedMilliseconds;
                DragonRules.Hurt(Mind, "clan:" + clanId, damage, D.OpinionPerDamage, D);
            }
            if (attacker.Code.Domain == "holyorder")
            {
                hurtByMs["order"] = entity.World.ElapsedMilliseconds;
                DragonRules.Hurt(Mind, "order", damage, D.OpinionPerDamage, D);
            }
            dirty = true;
            WyrmbondSystem.Instance?.Dragons?.KinHurt(this, attacker, damage);
        }

        /// <summary>A mate or young of this dragon was hurt nearby: it takes it personally and joins the fight.</summary>
        public void OnKinHurt(Entity attacker, double damage, bool young)
        {
            string key = KeyOf(attacker);
            DragonRules.Hurt(Mind, key, damage, young ? D.YoungOpinionPerDamage : D.MateOpinionPerDamage, D);
            hurtByMs[key] = entity.World.ElapsedMilliseconds;
            dirty = true;
            if (!IsYoung || Age >= D.FightAtAge) TaskTargets.Alert(entity, attacker);
            if (attacker is EntityPlayer ep && ep.Player is IServerPlayer sp && young) SayTo(sp, "kin-young", Attitude.Grudge);
        }

        public void OnEggStolen(IServerPlayer thief)
        {
            ChangeOpinion(thief.PlayerUID, D.EggThiefOpinion);
            Save();
            if (thief.Entity.Pos.DistanceTo(entity.Pos) < D.GrudgeHuntRange)
            {
                SayTo(thief, "thief", Attitude.Grudge);
                TaskTargets.Alert(entity, thief.Entity);
            }
        }

        public void ReceiveTribute(IServerPlayer player, ItemStack stack, int value)
        {
            double before = OpinionOf(player.PlayerUID);
            DragonRules.Tribute(Mind, player.PlayerUID, value, D);
            AddToHoard(stack);
            Save();
            double after = OpinionOf(player.PlayerUID);
            var att = DragonRules.AttitudeOf(after, false, D);
            if (before <= D.GrudgeAt && after > D.GrudgeAt) SayTo(player, "forgive", att, force: true);
            else SayTo(player, "tribute", att, force: true);
        }

        public void AddFood(double amount)
        {
            if (amount <= 0) return;
            // A full dragon holds what one clutch needs; the rest of a big kill is wasted.
            Mind.Food = Math.Min(D.FoodPerEgg, Mind.Food + amount);
            dirty = true;
        }

        public override void OnInteract(EntityAgent byEntity, ItemSlot itemslot, Vec3d hitPosition, EnumInteractMode mode, ref EnumHandling handled)
        {
            // Tribute to dragons that don't bargain (the hostile ones). Bargaining dragons route tribute here themselves.
            if (sapi == null || mode != EnumInteractMode.Interact || !entity.Alive || !Cfg.EnableDragonMinds || Blighted) return;
            if (entity.HasBehavior<EntityBehaviorDragonBargain>()) return;
            if (byEntity is not EntityPlayer eplr || eplr.Player is not IServerPlayer player || itemslot.Itemstack == null) return;
            int value = BargainRules.ValueOf(itemslot.Itemstack.Collectible.Code.ToString(), Cfg.Bargain);
            if (value <= 0) return;
            handled = EnumHandling.PreventSubsequent;
            var given = itemslot.TakeOut(1);
            itemslot.MarkDirty();
            if (player.WorldData.CurrentGameMode == EnumGameMode.Creative) given = given?.Clone();
            if (given != null) ReceiveTribute(player, given, value);
        }

        // ---------------- AI gating ----------------
        /// <summary>
        /// A dragon living next to an ork clan learns to leave it be, as big predators leave a well-armed neighbour alone:
        /// its orks aren't prey unless the clan has hurt the dragon lately or the dragon holds a grudge against it.
        /// False = don't attack this target.
        /// </summary>
        bool LeavesNeighbourBe(Entity target)
        {
            if (IsMurmur(target)) return true; // blighted orks, thralls: never spared
            if (InVendettaWith(target)) return true;
            // Orks: with DragonsSpareOrks every clan's orks (and wild orks) are left alone; otherwise only neighbour clans.
            int clanId = target.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey);
            bool ork = clanId > 0 || Glob.MatchAny(Cfg.OrkCodes, target.Code.ToString());
            if (ork)
            {
                string ck = clanId > 0 ? "clan:" + clanId : null;
                if (HurtRecently(KeyOf(target)) || (ck != null && HurtRecently(ck))) return true;
                if (ck != null && Mind.Opinions.TryGetValue(ck, out var op) && op <= D.GrudgeAt) return true;
                if (D.SpareOrks) return false;
                if (clanId <= 0 || D.NeighbourClanRange <= 0) return true;
                var clan = WyrmbondSystem.Instance?.Clans?.Get(clanId);
                if (clan == null) return true;
                var home = Nest ?? entity.Pos.XYZ;
                double dx = clan.X - home.X, dz = clan.Z - home.Z;
                return dx * dx + dz * dz > D.NeighbourClanRange * D.NeighbourClanRange;
            }
            // People of the Holy Order on their own land: a settlement that size is left alone unless it picks a fight.
            if (D.SpareOrderLand && target is not EntityPlayer && target.Code.Domain == "holyorder")
            {
                if (HurtRecently(KeyOf(target)) || HurtRecently("order")) return true;
                if (Mind.Opinions.TryGetValue("order", out var op) && op <= D.GrudgeAt) return true;
                var clans = WyrmbondSystem.Instance?.Clans;
                if (clans != null && clans.InOrderLand(target.Pos.X, target.Pos.Z, target.Pos.Dimension)) return false;
            }
            return true;
        }

        bool HurtRecently(string key, double seconds = 30) =>
            key != null && hurtByMs.TryGetValue(key, out var t) && entity.World.ElapsedMilliseconds - t < seconds * 1000;

        bool ShouldExecuteTask(IAiTask task)
        {
            if (!Cfg.EnableDragonMinds) return true;
            if (IsYoung && Age < D.FightAtAge && TaskTargets.IsAttack(task)) return false;
            if (IsYoung && TaskTargets.IsWander(task) && FollowTarget() != null) return false;
            if (Blighted) return BlightedMayDo(task);
            if (Bonded) return true; // the mount behavior governs bonded dragons

            var target = TaskTargets.Of(task);
            if (target != null && TaskTargets.IsAttack(task) && !LeavesNeighbourBe(target)) return false;
            if (target is not EntityPlayer plr || !TaskTargets.IsTargeting(task)) return true;
            string key = plr.PlayerUID;
            if (HurtRecently(key)) return true;
            var att = AttitudeTo(plr);
            switch (att)
            {
                case Attitude.Grudge: return true;
                case Attitude.Respect:
                case Attitude.Bonded: return false;
            }
            // Strangers get a warning first. After it, only those who stay close are attacked.
            if (!TaskTargets.IsAttack(task)) return true;
            long now = entity.World.ElapsedMilliseconds;
            if (!warnedAtMs.TryGetValue(key, out var warned))
            {
                if (plr.Player is IServerPlayer sp) Warn(sp, att);
                return false;
            }
            if (now - warned < Cfg.DragonWarningSeconds * 1000) return false;
            double d = plr.Pos.DistanceTo(entity.Pos);
            var nest = Nest;
            bool nearNest = nest != null && plr.Pos.XYZ.DistanceTo(nest) < Cfg.DragonTerritoryRange;
            return d < Cfg.DragonTerritoryRange || nearNest;
        }

        void Warn(IServerPlayer sp, Attitude att)
        {
            warnedAtMs[sp.PlayerUID] = entity.World.ElapsedMilliseconds;
            SayTo(sp, "warn", att, force: true);
        }

        // ---------------- ticking ----------------
        public override void OnGameTick(float dt)
        {
            if (sapi != null && unstickTo != null) FlyHome();
            if (capi != null)
            {
                if (!IsYoung) return;
                sizeAccum += dt;
                if (sizeAccum > 10) { sizeAccum = 0; ApplySize(false); }
                return;
            }
            if (sapi == null || !entity.Alive || !Cfg.EnableDragonMinds) return;
            slowAccum += dt; speechAccum += dt; hoardAccum += dt;
            if (slowAccum < 2f) return;
            var gov = WyrmbondSystem.Instance?.Governor;
            double factor = gov?.Factor ?? 1;
            // Under load, think less often (never less than every 10 s).
            if (slowAccum < Math.Min(10, 2 / Math.Max(0.2, factor))) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            float elapsed = slowAccum;
            slowAccum = 0;

            if (DragonRules.Decay(Mind, entity.World.Calendar.TotalDays, D)) dirty = true;
            if (IsYoung) TickYoung();
            if (!Blighted) HuntGrudges();
            if (!Blighted) TickVendetta();
            bool blightBusy = vendettaGroup == null && TickBlight();
            if (vendettaGroup == null && !blightBusy && !Blighted) HuntForFood();
            if (!Blighted) TickNest();
            if (vendettaGroup == null && !blightBusy) Unstick();
            if (speechAccum > 5) { speechAccum = 0; if (!Blighted) GreetNearby(); }
            if (hoardAccum > D.HoardScanSeconds) { hoardAccum = 0; TickHoard(); }
            else if (hoardTargetId != 0) TickHoard();
            if (dirty) Save();
            gov?.Spent(sw.Elapsed.TotalMilliseconds);
        }

        Entity FollowTarget()
        {
            if (!IsYoung) return null;
            string imprint = ImprintUid;
            if (imprint != null && !Bonded)
            {
                var p = entity.World.PlayerByUid(imprint)?.Entity;
                if (p != null && p.Pos.Dimension == entity.Pos.Dimension) return p;
            }
            long mother = ParentId;
            if (mother != 0)
            {
                var m = entity.World.GetEntityById(mother);
                if (m != null && m.Alive) return m;
            }
            return null;
        }

        void TickYoung()
        {
            ApplySize(false);
            if (Age >= 1)
            {
                entity.WatchedAttributes.RemoveAttribute(YoungKey);
                ApplySize(true);
                sapi.Logger.Notification("[wyrmbond] {0} ({1}) is grown", Name, entity.EntityId);
                // A wild dragon that grew up claims its own nest where it stands, away from its parents.
                if (!Bonded && Mind.MateId == 0) { Mind.HasNest = false; dirty = true; }
                return;
            }
            if (Bonded) return;
            var follow = FollowTarget();
            if (follow == null || TaskTargets.InCombat(entity)) return;
            double d = follow.Pos.DistanceTo(entity.Pos);
            if (d > D.FollowParentDistance && d < 160)
                entity.GetBehavior<EntityBehaviorDirected>()?.MoveTo(follow.Pos.XYZ, 0.035f, 3, 6, vetoAttack: false, reason: "follow parent");
        }

        void HuntGrudges()
        {
            if (Bonded || (IsYoung && Age < D.FightAtAge) || TaskTargets.InCombat(entity)) return;
            IServerPlayer worst = null; double worstOp = D.GrudgeAt;
            foreach (var p in sapi.World.AllOnlinePlayers)
            {
                if (p is not IServerPlayer sp || sp.Entity == null || !sp.Entity.Alive) continue;
                if (sp.WorldData.CurrentGameMode == EnumGameMode.Creative || sp.WorldData.CurrentGameMode == EnumGameMode.Spectator) continue;
                if (sp.Entity.Pos.Dimension != entity.Pos.Dimension) continue;
                if (sp.Entity.Pos.DistanceTo(entity.Pos) > D.GrudgeHuntRange) continue;
                double op = OpinionOf(sp.PlayerUID);
                if (op <= worstOp) { worstOp = op; worst = sp; }
            }
            if (worst == null) return;
            if (!lastSpokeMs.ContainsKey(worst.PlayerUID + "#hunt") || entity.World.ElapsedMilliseconds - lastSpokeMs[worst.PlayerUID + "#hunt"] > 60000)
            {
                lastSpokeMs[worst.PlayerUID + "#hunt"] = entity.World.ElapsedMilliseconds;
                SayTo(worst, "hunt", Attitude.Grudge, force: true);
            }
            TaskTargets.Alert(entity, worst.Entity);
            if (worst.Entity.Pos.DistanceTo(entity.Pos) > 12)
                entity.GetBehavior<EntityBehaviorDirected>()?.MoveTo(worst.Entity.Pos.XYZ, 0.05f, 4, 4, vetoAttack: false, reason: "grudge", pathfind: true);
        }

        long preyId; double lastPreySearchMs = -1e9, lastNoPreyLogMs = -1e9;

        /// <summary>
        /// A hungry dragon hunts: it picks the nearest game animal around its lair or nest, flies at it and lets its own
        /// attack AI do the killing. Food comes only from what it kills (see DragonSystem). Neighbour clans are left alone.
        /// </summary>
        Vec3d herdTarget;
        double herdUntilMs;

        void HuntForFood()
        {
            if (Bonded || (IsYoung && Age < D.FightAtAge) || Mind.Food >= D.FoodPerEgg || TaskTargets.InCombat(entity)) return;
            double now = entity.World.ElapsedMilliseconds;
            var prey = preyId != 0 ? entity.World.GetEntityById(preyId) : null;
            if (prey == null || !prey.Alive)
            {
                preyId = 0;
                // Flying to a herd Living Wild told it about: search again on arrival.
                if (herdTarget != null && now < herdUntilMs)
                {
                    if (entity.Pos.XYZ.HorizontalSquareDistanceTo(herdTarget) > 40 * 40)
                    {
                        entity.GetBehavior<EntityBehaviorDirected>()?.MoveTo(herdTarget.AddCopy(0, 12, 0), 0.05f, 8, 6, vetoAttack: false, reason: "hunt", pathfind: false);
                        return;
                    }
                    herdTarget = null; lastPreySearchMs = 0;
                }
                if (now - lastPreySearchMs < D.HuntSearchSeconds * 1000) return;
                lastPreySearchMs = now;
                var lair = entity.WatchedAttributes.GetTreeAttribute("wyrmbondLair");
                var home = Nest ?? (lair != null ? new Vec3d(lair.GetDouble("x"), lair.GetDouble("y"), lair.GetDouble("z")) : entity.Pos.XYZ);
                var codes = Cfg.DragonPreyCodes;
                bool IsPrey(Entity e) => e.Alive && e != entity && e is not EntityPlayer && Glob.MatchAny(codes, e.Code.ToString()) && LeavesNeighbourBe(e);
                // Around where it is first, then around home.
                prey = entity.World.GetNearestEntity(entity.Pos.XYZ, (float)D.HuntRange, (float)D.HuntRange, IsPrey)
                    ?? entity.World.GetNearestEntity(home, (float)D.HuntRange, (float)D.HuntRange, IsPrey);
                if (prey == null && herdTarget == null)
                {
                    // Living Wild (soft dependency) knows where herds live, well beyond what the dragon can see.
                    var herd = Systems.LivingWild.NearestHerd(sapi, home.X, home.Z, D.HuntRange * D.HerdRangeFactor, codes);
                    if (herd != null)
                    {
                        herdTarget = herd.Value.pos; herdUntilMs = now + 240000;
                        sapi.Logger.Notification("[wyrmbond] {0} is hungry and flies to a herd of {1} at {2:0} {3:0}", Name, herd.Value.count, herdTarget.X, herdTarget.Z);
                        return;
                    }
                }
                if (prey == null)
                {
                    if (now - lastNoPreyLogMs > 600000) { lastNoPreyLogMs = now; sapi.Logger.Notification("[wyrmbond] {0} is hungry ({1:0}/{2:0}) but finds no prey within {3:0} blocks of itself ({4:0} {5:0}) or home ({6:0} {7:0})", Name, Mind.Food, D.FoodPerEgg, D.HuntRange, entity.Pos.X, entity.Pos.Z, home.X, home.Z); }
                    return;
                }
                preyId = prey.EntityId;
                sapi.Logger.Notification("[wyrmbond] {0} hunts {1} #{2}", Name, prey.Code, prey.EntityId);
            }
            TaskTargets.Alert(entity, prey);
            if (prey.Pos.DistanceTo(entity.Pos) > 6)
                entity.GetBehavior<EntityBehaviorDirected>()?.MoveTo(prey.Pos.XYZ, 0.05f, 3, 6, vetoAttack: false, reason: "hunt", pathfind: false);
        }

        Vec3d stillAt, unstickTo; double stillSinceMs, unstickUntilMs;

        /// <summary>
        /// For a dragon that ignores the walk order (a Fantasy Creatures flyer hanging in the air): it flies home under its
        /// own motion for up to 30 s, at a dragon's ordinary flying pace. No teleport.
        /// </summary>
        void FlyHome()
        {
            if (unstickTo == null) return;
            if (entity.World.ElapsedMilliseconds > unstickUntilMs || TaskTargets.InCombat(entity)) { unstickTo = null; return; }
            var d = unstickTo.SubCopy(entity.Pos.XYZ);
            double len = d.Length();
            if (len < 4) { unstickTo = null; return; }
            double v = 0.06; // blocks per tick (about 1.8 blocks/s)
            entity.Pos.Motion.Set(d.X / len * v, Math.Clamp(d.Y / len * v, -0.08, 0.08), d.Z / len * v);
        }

        /// <summary>
        /// A dragon that hasn't moved a block in 3 minutes with nothing to do (Fantasy Creatures' flyers can hang in the air
        /// once their flight task ends) heads for home: its lair, its nest, or its mate.
        /// </summary>
        void Unstick()
        {
            if (Bonded || TaskTargets.InCombat(entity)) { stillAt = null; return; }
            double now = entity.World.ElapsedMilliseconds;
            var p = entity.Pos.XYZ;
            if (stillAt == null || stillAt.SquareDistanceTo(p) > 1) { stillAt = p; stillSinceMs = now; return; }
            if (now - stillSinceMs < 180000) return;
            stillSinceMs = now;
            var lair = entity.WatchedAttributes.GetTreeAttribute("wyrmbondLair");
            Vec3d home = lair != null ? new Vec3d(lair.GetDouble("x"), lair.GetDouble("y"), lair.GetDouble("z")) : Nest;
            if (home == null && Mind.MateId != 0) home = entity.World.GetEntityById(Mind.MateId)?.Pos.XYZ;
            if (home == null)
            {
                // Nowhere to go: come down to the ground below.
                int gy = entity.World.BlockAccessor.GetRainMapHeightAt((int)p.X, (int)p.Z);
                home = new Vec3d(p.X, gy + 1, p.Z);
            }
            unstickTo = home; unstickUntilMs = now + 30000;
            sapi.Logger.Notification("[wyrmbond] {0} had hung still at {1:0} {2:0} {3:0} for 3 minutes ({4}); heading for {5:0} {6:0} {7:0}", Name, p.X, p.Y, p.Z, entity.Code.Path, home.X, home.Y, home.Z);
            entity.GetBehavior<EntityBehaviorDirected>()?.MoveTo(home, 0.04f, 4, 30, vetoAttack: false, reason: "unstick", pathfind: false);
        }

        void TickNest()
        {
            // Lair dragons are leashed by the lair system; mated dragons without a lair keep to their nest.
            var nest = Nest;
            if (nest == null || Bonded || entity.WatchedAttributes.HasAttribute("wyrmbondLair") || TaskTargets.InCombat(entity)) return;
            if (entity.Pos.XYZ.HorizontalSquareDistanceTo(nest) > D.NestLeash * D.NestLeash)
                entity.GetBehavior<EntityBehaviorDirected>()?.MoveTo(nest, 0.03f, 3, 20, vetoAttack: false, reason: "nest");
        }

        void GreetNearby()
        {
            foreach (var p in sapi.World.AllOnlinePlayers)
            {
                if (p is not IServerPlayer sp || sp.Entity == null || !sp.Entity.Alive || sp.Entity.Pos.Dimension != entity.Pos.Dimension) continue;
                if (sp.WorldData.CurrentGameMode == EnumGameMode.Spectator) continue;
                if (sp.Entity.Pos.DistanceTo(entity.Pos) > D.SpeechRange) continue;
                var att = AttitudeTo(sp.Entity);
                bool first = !Mind.Met.Contains(sp.PlayerUID);
                if (first)
                {
                    Mind.Met.Add(sp.PlayerUID);
                    dirty = true;
                    // Hostile dragons warn on first sight; bargaining ones introduce themselves.
                    if (att is Attitude.Neutral or Attitude.Wary && !entity.HasBehavior<EntityBehaviorDragonBargain>() && !Bonded) Warn(sp, att);
                    else SayTo(sp, "meet", att, force: true);
                }
                else SayTo(sp, "greet", att);
            }
        }

        // ---------------- hoard ----------------
        void TickHoard()
        {
            var nest = Nest;
            if (nest == null || Bonded || IsYoung || TaskTargets.InCombat(entity)) { hoardTargetId = 0; return; }
            if (hoardTargetId != 0)
            {
                var it = entity.World.GetEntityById(hoardTargetId) as EntityItem;
                if (it == null || !it.Alive || it.Itemstack == null) { hoardTargetId = 0; return; }
                if (it.Pos.DistanceTo(entity.Pos) < 3.5)
                {
                    var stack = it.Itemstack.Clone();
                    it.Die(EnumDespawnReason.PickedUp);
                    AddToHoard(stack);
                    sapi.Logger.Notification("[wyrmbond] {0} took {1}x {2} into its hoard at {3}", Name, stack.StackSize, stack.Collectible.Code, entity.Pos.AsBlockPos);
                    hoardTargetId = 0;
                    Save();
                }
                else entity.GetBehavior<EntityBehaviorDirected>()?.MoveTo(it.Pos.XYZ, 0.03f, 2, 10, vetoAttack: false, reason: "hoard", pathfind: true);
                return;
            }
            var found = entity.World.GetEntitiesAround(nest, (float)D.HoardRadius, (float)D.HoardRadius / 2, e => e is EntityItem ei && ei.Alive && ei.Itemstack != null && IsTreasure(ei.Itemstack));
            var pick = found.OrderBy(e => e.Pos.DistanceTo(entity.Pos)).FirstOrDefault();
            if (pick != null) hoardTargetId = pick.EntityId;
        }

        public static bool IsTreasure(ItemStack stack) =>
            stack?.Collectible?.Code != null && (Glob.MatchAny(Cfg.HoardItems, stack.Collectible.Code.ToString()) || BargainRules.ValueOf(stack.Collectible.Code.ToString(), Cfg.Bargain) > 0);

        public void AddToHoard(ItemStack stack)
        {
            if (stack == null || stack.StackSize <= 0) return;
            var t = entity.Attributes.GetTreeAttribute(HoardKey);
            if (t == null) { t = new TreeAttribute(); entity.Attributes[HoardKey] = t; }
            // Merge into an existing stack of the same thing where it fits.
            foreach (var kv in t)
            {
                var have = t.GetItemstack(kv.Key);
                have?.ResolveBlockOrItem(entity.World);
                if (have?.Collectible != null && have.Equals(entity.World, stack, GlobalConstants.IgnoredStackAttributes) && have.StackSize + stack.StackSize <= have.Collectible.MaxStackSize)
                {
                    have.StackSize += stack.StackSize;
                    t.SetItemstack(kv.Key, have);
                    return;
                }
            }
            int i = 0;
            while (t.HasAttribute("s" + i)) i++;
            t.SetItemstack("s" + i, stack);
            MakePersistent();
        }

        public List<ItemStack> HoardStacks()
        {
            var list = new List<ItemStack>();
            var t = entity.Attributes.GetTreeAttribute(HoardKey);
            if (t == null) return list;
            foreach (var kv in t)
            {
                var s = t.GetItemstack(kv.Key);
                if (s == null) continue;
                s.ResolveBlockOrItem(entity.World);
                if (s.Collectible != null) list.Add(s);
            }
            return list;
        }

        public override void OnEntityDeath(DamageSource damageSourceForDeath)
        {
            if (sapi == null) return;
            // The hoard falls where the dragon dies: the real items it gathered, nothing more.
            var stacks = HoardStacks();
            foreach (var s in stacks) entity.World.SpawnItemEntity(s, entity.Pos.XYZ.AddCopy(0, 0.5, 0));
            entity.Attributes.RemoveAttribute(HoardKey);
            if (stacks.Count > 0) sapi.Logger.Notification("[wyrmbond] {0} died; its hoard of {1} stacks fell at {2}", Name, stacks.Count, entity.Pos.AsBlockPos);
            WyrmbondSystem.Instance?.Dragons?.OnMindDied(this);
        }

        // ---------------- speech ----------------
        public bool SayTo(IServerPlayer player, string topic, Attitude att, bool force = false)
        {
            if (player == null || !Cfg.EnableDragonMinds || Blighted) return false;
            long now = entity.World.ElapsedMilliseconds;
            if (!force && lastSpokeMs.TryGetValue(player.PlayerUID, out var last) && now - last < D.SpeechCooldownSeconds * 1000) return false;
            string line = DragonVoice.Line(topic, att, entity.World.Rand, Name, player.PlayerName, this);
            if (line == null) return false;
            lastSpokeMs[player.PlayerUID] = now;
            DragonVoice.Speak(sapi, entity, Name, line, D.SpeechRange);
            return true;
        }

        /// <summary>Answers what a player said nearby.</summary>
        public void Answer(IServerPlayer player, string message)
        {
            var topic = DragonSpeech.Classify(message, Mind.Name?.Split(' ')[0]);
            var att = AttitudeTo(player.Entity);
            if (topic == DragonSpeech.Topic.Leave && att != Attitude.Bonded && att != Attitude.Respect) { ChangeOpinion(player.PlayerUID, -5); }
            if (topic == DragonSpeech.Topic.Unknown && entity.World.Rand.NextDouble() < 0.6) return;
            SayTo(player, topic.ToString().ToLowerInvariant(), att, force: true);
        }

        public override void GetInfoText(StringBuilder infotext)
        {
            var w = entity.WatchedAttributes.GetTreeAttribute(WatchKey);
            if (w == null) return;
            string name = w.GetString("name");
            if (!string.IsNullOrEmpty(name)) infotext.AppendLine(Lang.Get("wyrmbond:info-name", name, Lang.Get("wyrmbond:sex-" + w.GetString("sex"))));
            string mate = w.GetString("mateName");
            if (w.GetLong("mate") != 0 && mate != null) infotext.AppendLine(Lang.Get("wyrmbond:info-mate", mate));
            if (IsYoung) infotext.AppendLine(Lang.Get("wyrmbond:info-young", (int)(Age * 100)));
        }

        public override string PropertyName() => Code;
    }
}
