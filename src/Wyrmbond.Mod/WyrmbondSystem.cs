using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Wyrmbond.Core;
using Wyrmbond.Mod.Behaviors;
using Wyrmbond.Mod.Systems;

namespace Wyrmbond.Mod
{
    /// <summary>
    /// Add-on for Fantasy Creatures (Reborn). Ships none of its files: at load time it adds our own behaviors to its
    /// entity types (matched by code globs from the config) and applies the optional spawn/health/drop tuning.
    /// </summary>
    public class WyrmbondSystem : ModSystem
    {
        public static WyrmbondConfig Config;
        public static WyrmbondSystem Instance;
        const string ConfigFile = "wyrmbond.json";

        ICoreServerAPI sapi;
        public LairSystem Lairs;
        public WarbandDirector Warbands;
        public OrkClanSystem Clans;
        public WorldKeeper Keeper;
        public DragonSystem Dragons;
        public LoadGovernor Governor;
        readonly List<string> injectionReport = new();

        public override double ExecuteOrder() => 0.3;

        public override void Start(ICoreAPI api)
        {
            Instance = this;
            api.RegisterEntityBehaviorClass(EntityBehaviorWyrmMount.Code, typeof(EntityBehaviorWyrmMount));
            api.RegisterEntityBehaviorClass(EntityBehaviorDirected.Code, typeof(EntityBehaviorDirected));
            api.RegisterEntityBehaviorClass(EntityBehaviorDragonBargain.Code, typeof(EntityBehaviorDragonBargain));
            api.RegisterEntityBehaviorClass(EntityBehaviorAttackerMemory.Code, typeof(EntityBehaviorAttackerMemory));
            api.RegisterEntityBehaviorClass(EntityBehaviorClansman.Code, typeof(EntityBehaviorClansman));
            api.RegisterEntityBehaviorClass(EntityBehaviorDragonMind.Code, typeof(EntityBehaviorDragonMind));
            api.RegisterEntityBehaviorClass(EntityBehaviorCaptive.Code, typeof(EntityBehaviorCaptive));
            api.RegisterBlockClass(Blocks.BlockDragonEgg.ClassName, typeof(Blocks.BlockDragonEgg));
            api.RegisterBlockEntityClass(Blocks.BlockEntityDragonEgg.ClassName, typeof(Blocks.BlockEntityDragonEgg));
            api.RegisterMountable(WyrmSeat.ClassName, WyrmSeat.GetMountable);

            api.Network.RegisterChannel("wyrmbond").RegisterMessageType<ConfigPacket>();
        }

        public override void StartClientSide(Vintagestory.API.Client.ICoreClientAPI capi)
        {
            // Until the server sends its config, use defaults. The rider's client runs the flight, so it needs the server's numbers.
            Config ??= new WyrmbondConfig();
            capi.Network.GetChannel("wyrmbond").SetMessageHandler<ConfigPacket>(p =>
            {
                try { Config = ParseConfig(p.Json) ?? Config; }
                catch (Exception e) { capi.Logger.Warning("[wyrmbond] Bad config from server: {0}", e.Message); }
            });
        }

        public override void Dispose()
        {
            WorldKeeper.Uninstall();
            base.Dispose();
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;
            LoadConfig(api);
            Governor = new LoadGovernor(api);
            Lairs = new LairSystem(api, () => Config);
            Warbands = new WarbandDirector(api, () => Config);
            // Always constructed so saved clans survive; it does nothing while EnableOrkClans is false.
            Clans = new OrkClanSystem(api, () => Config);
            Dragons = new DragonSystem(api, () => Config);
            Keeper = new WorldKeeper(api, () => Config);
            if (Config.KeepWorldAlive) KeepWorldRunning(api);
            RegisterCommands(api);
            var channel = api.Network.GetChannel("wyrmbond");
            api.Event.PlayerJoin += plr => channel.SendPacket(new ConfigPacket { Json = Newtonsoft.Json.JsonConvert.SerializeObject(Config) }, plr);
        }

        /// <summary>PassTimeWhenEmpty isn't in the public API, so set it on the server's config object by name (in memory only).</summary>
        static void KeepWorldRunning(ICoreServerAPI api)
        {
            try
            {
                var cfg = api.Server.Config;
                var prop = cfg?.GetType().GetProperty("PassTimeWhenEmpty");
                if (prop == null) { api.Logger.Warning("[wyrmbond] Can't find PassTimeWhenEmpty; set it to true in serverconfig.json or the world pauses while nobody is online."); return; }
                if (!(bool)prop.GetValue(cfg))
                {
                    prop.SetValue(cfg, true);
                    api.Logger.Notification("[wyrmbond] PassTimeWhenEmpty switched on so clans and dragons keep living while nobody is online (KeepWorldAlive).");
                }
            }
            catch (Exception e) { api.Logger.Warning("[wyrmbond] Could not switch on PassTimeWhenEmpty: {0}", e.Message); }
        }

        static readonly Newtonsoft.Json.JsonSerializerSettings JsonSettings = new() { ObjectCreationHandling = Newtonsoft.Json.ObjectCreationHandling.Replace };

        public static WyrmbondConfig ParseConfig(string json) => Newtonsoft.Json.JsonConvert.DeserializeObject<WyrmbondConfig>(json, JsonSettings);

        void LoadConfig(ICoreAPI api)
        {
            // Read it ourselves with Replace semantics: the default loader would append to the default lists on every start.
            string path = System.IO.Path.Combine(GamePaths.ModConfig, ConfigFile);
            try
            {
                Config = System.IO.File.Exists(path) ? ParseConfig(System.IO.File.ReadAllText(path)) : null;
            }
            catch (Exception e)
            {
                api.Logger.Error("[wyrmbond] {0} is broken ({1}); using defaults and not overwriting it.", ConfigFile, e.Message);
                Config = new WyrmbondConfig();
                return;
            }
            Config ??= new WyrmbondConfig();
            api.StoreModConfig(Config, ConfigFile);
        }

        // ---------------- injection ----------------
        public override void AssetsFinalize(ICoreAPI api)
        {
            if (api.Side != EnumAppSide.Server) return;
            Config ??= new WyrmbondConfig();
            var cfg = Config;
            injectionReport.Clear();
            int fc = 0;

            foreach (var type in api.World.EntityTypes)
            {
                string code = type.Code.ToString();
                if (type.Code.Domain == "fantasycreatures") fc++;

                if (type.Code.Path == "player" && type.Code.Domain == "game")
                {
                    AddServerBehavior(type, new JObject { ["code"] = EntityBehaviorAttackerMemory.Code });
                    // First in the list, so a lethal ork blow can be turned into a capture before health takes it.
                    PrependServerBehavior(type, new JObject { ["code"] = EntityBehaviorCaptive.Code });
                    continue;
                }

                bool tameable = Glob.MatchAny(cfg.TameableDragonCodes, code);
                bool friendly = Glob.MatchAny(cfg.FriendlyDragonCodes, code);
                bool ork = Glob.MatchAny(cfg.OrkCodes, code);
                bool goblin = Glob.MatchAny(cfg.GoblinCodes, code);
                var added = new List<string>();

                if (tameable || friendly || ork || goblin)
                {
                    if (HasTaskAi(type))
                    {
                        AddServerBehavior(type, new JObject { ["code"] = EntityBehaviorDirected.Code });
                        added.Add("directed");
                    }
                }
                if (tameable && !friendly)
                {
                    var mount = new JObject
                    {
                        ["code"] = EntityBehaviorWyrmMount.Code,
                        ["seats"] = new JArray(new JObject
                        {
                            ["seatId"] = "pilot",
                            ["apName"] = "wyrmbond-noap",
                            ["selectionBox"] = "wyrmbond-noap",
                            ["controllable"] = true,
                            ["eyeHeight"] = cfg.RiderEyeHeight,
                        }),
                    };
                    // Both sides: the rider's client runs the dragon's flight physics, like vanilla mounts.
                    AddServerBehavior(type, mount);
                    AddClientBehavior(type, (JObject)mount.DeepClone());
                    added.Add("mount");
                }
                if (Glob.MatchAny(cfg.ClanOrkCodes, code) && HasTaskAi(type))
                {
                    AddServerBehavior(type, new JObject { ["code"] = EntityBehaviorClansman.Code });
                    added.Add("clansman");
                }
                if (Glob.MatchAny(cfg.DragonMindCodes, code))
                {
                    // Both sides: the client scales hatchlings.
                    var mind = new JObject { ["code"] = EntityBehaviorDragonMind.Code };
                    AddServerBehavior(type, mind);
                    AddClientBehavior(type, (JObject)mind.DeepClone());
                    added.Add("mind");
                }
                if (Glob.MatchAny(cfg.CaptureCodes, code) && HasTaskAi(type))
                {
                    PrependServerBehavior(type, new JObject { ["code"] = EntityBehaviorCaptive.Code });
                    added.Add("captive");
                }
                if (friendly)
                {
                    AddServerBehavior(type, new JObject { ["code"] = EntityBehaviorDragonBargain.Code });
                    added.Add("bargain");
                }

                foreach (var g in cfg.Tuning)
                {
                    if (!Glob.MatchAny(g.Codes, code)) continue;
                    string t = ApplyTuning(type, g);
                    if (t != null) added.Add(t);
                    break;
                }

                if (added.Count > 0) injectionReport.Add(code + ": " + string.Join(", ", added));
            }

            if (fc == 0)
                api.Logger.Warning("[wyrmbond] No fantasycreatures entities found. Is Fantasy Creatures Reborn installed? Wyrmbond does nothing without it.");
            api.Logger.Notification("[wyrmbond] Added behaviors/tuning to {0} entity types ({1} fantasycreatures types seen).", injectionReport.Count, fc);
        }

        static bool HasTaskAi(EntityProperties type) =>
            type.Server?.BehaviorsAsJsonObj?.Any(b => b["code"].AsString() == "taskai") == true;

        static void AddServerBehavior(EntityProperties type, JObject json)
        {
            if (type.Server == null) return;
            type.Server.BehaviorsAsJsonObj = Append(type.Server.BehaviorsAsJsonObj, json);
        }

        static void PrependServerBehavior(EntityProperties type, JObject json)
        {
            if (type.Server == null) return;
            var arr = type.Server.BehaviorsAsJsonObj ?? Array.Empty<JsonObject>();
            string code = json["code"].ToString();
            if (arr.Any(b => b["code"].AsString() == code)) return;
            type.Server.BehaviorsAsJsonObj = new[] { new JsonObject(json) }.Concat(arr).ToArray();
        }

        static void AddClientBehavior(EntityProperties type, JObject json)
        {
            if (type.Client == null) return;
            type.Client.BehaviorsAsJsonObj = Append(type.Client.BehaviorsAsJsonObj, json);
        }

        static JsonObject[] Append(JsonObject[] arr, JObject json)
        {
            string code = json["code"].ToString();
            arr ??= Array.Empty<JsonObject>();
            if (arr.Any(b => b["code"].AsString() == code)) return arr;
            return arr.Append(new JsonObject(json)).ToArray();
        }

        static string ApplyTuning(EntityProperties type, TuningGroup g)
        {
            var parts = new List<string>();
            var sc = type.Server?.SpawnConditions;
            if (sc != null)
            {
                if (!g.Spawn)
                {
                    if (sc.Runtime != null) sc.Runtime.Chance = 0;
                    if (sc.Worldgen != null) sc.Worldgen.TriesPerChunk = NatFloat.Zero;
                    parts.Add("spawn off");
                }
                else if (g.SpawnChanceMultiplier != 1 || g.MaxQuantityMultiplier != 1)
                {
                    if (sc.Runtime != null)
                    {
                        sc.Runtime.Chance *= g.SpawnChanceMultiplier;
                        sc.Runtime.MaxQuantity = Math.Max(0, (int)Math.Round(sc.Runtime.MaxQuantity * g.MaxQuantityMultiplier));
                    }
                    if (sc.Worldgen?.TriesPerChunk != null)
                    {
                        var t = sc.Worldgen.TriesPerChunk;
                        sc.Worldgen.TriesPerChunk = NatFloat.create(t.dist, (float)(t.avg * g.SpawnChanceMultiplier), (float)(t.var * g.SpawnChanceMultiplier));
                    }
                    parts.Add($"spawn x{g.SpawnChanceMultiplier}/qty x{g.MaxQuantityMultiplier}");
                }
            }

            if (g.HealthMultiplier != 1 && type.Server?.BehaviorsAsJsonObj != null)
            {
                var arr = type.Server.BehaviorsAsJsonObj;
                for (int i = 0; i < arr.Length; i++)
                {
                    if (arr[i]["code"].AsString() != "health") continue;
                    var tok = arr[i].Token.DeepClone() as JObject;
                    if (tok == null) continue;
                    foreach (var key in new[] { "maxhealth", "currenthealth", "maxHealth", "currentHealth" })
                        if (tok[key] != null && tok[key].Type is JTokenType.Float or JTokenType.Integer) tok[key] = tok[key].Value<double>() * g.HealthMultiplier;
                    foreach (var key in new[] { "maxhealthByType", "currenthealthByType", "maxHealthByType", "currentHealthByType" })
                        if (tok[key] is JObject byType)
                            foreach (var p in byType.Properties().ToList())
                                if (p.Value.Type is JTokenType.Float or JTokenType.Integer) byType[p.Name] = p.Value.Value<double>() * g.HealthMultiplier;
                    arr[i] = new JsonObject(tok);
                    parts.Add($"health x{g.HealthMultiplier}");
                }
            }

            if (g.DropQuantityMultiplier != 1 && type.Drops != null)
            {
                foreach (var d in type.Drops)
                {
                    if (d?.Quantity == null) continue;
                    d.Quantity = NatFloat.create(d.Quantity.dist, (float)(d.Quantity.avg * g.DropQuantityMultiplier), (float)(d.Quantity.var * g.DropQuantityMultiplier));
                }
                parts.Add($"drops x{g.DropQuantityMultiplier}");
            }
            return parts.Count == 0 ? null : string.Join(" ", parts);
        }

        // ---------------- commands ----------------
        void RegisterCommands(ICoreServerAPI api)
        {
            var parsers = api.ChatCommands.Parsers;
            api.ChatCommands.Create("wyrmbond")
                .WithDescription("Wyrmbond: dragons, lairs and ork warbands for Fantasy Creatures")
                .RequiresPrivilege(Privilege.chat)
                .BeginSubCommand("scan")
                    .WithDescription("List Fantasy Creatures entity types and what Wyrmbond added to each (admin)")
                    .RequiresPrivilege(Privilege.controlserver)
                    .HandleWith(_ => Scan(api))
                .EndSubCommand()
                .BeginSubCommand("lairs")
                    .WithDescription("List dragon lairs (admin)")
                    .RequiresPrivilege(Privilege.controlserver)
                    .HandleWith(_ => TextCommandResult.Success(Lairs.Lairs.Count == 0 ? "No lairs." :
                        string.Join("\n", Lairs.Lairs.Select(l =>
                        {
                            var e = api.World.GetEntityById(l.EntityId);
                            string state = e == null ? "dragon not loaded" : $"dragon {(e.Alive ? "alive" : "dead")}, {e.State}, at {e.Pos.X:0} {e.Pos.Y:0} {e.Pos.Z:0}, mind {(e.GetBehavior<EntityBehaviorDragonMind>() != null ? "yes" : "no")}, behaviors: {string.Join(" ", e.SidedProperties?.Behaviors?.Select(b => b.PropertyName()) ?? Array.Empty<string>())}";
                            return $"{l.DragonCode} #{l.EntityId}, lair at {l.X:0} {l.Y:0} {l.Z:0}: {state}";
                        }))))
                .EndSubCommand()
                .BeginSubCommand("bands")
                    .WithDescription("Show tracked orks/goblins and current warbands (admin)")
                    .RequiresPrivilege(Privilege.controlserver)
                    .HandleWith(_ => TextCommandResult.Success($"Tracking {Warbands.TrackedCount} orks/goblins. Bands: " +
                        string.Join("; ", Warbands.Bands.Where(b => b.Members.Count > 1).Select(b => $"{b.Members.Count} near {b.Leader.X:0} {b.Leader.Z:0}"))))
                .EndSubCommand()
                .BeginSubCommand("clans")
                    .WithDescription("List ork clans (admin)")
                    .RequiresPrivilege(Privilege.controlserver)
                    .HandleWith(_ => TextCommandResult.Success($"Load headroom {Governor.Factor:0.00} ({(Governor.Shared ? "shared holyorder governor" : "local measurement")}). Keep-alive {Keeper?.Status}\n" + Clans.Describe()))
                .EndSubCommand()
                .BeginSubCommand("foundclan")
                    .WithDescription("Make the wild orks within 32 blocks of you found a clan (admin, for testing)")
                    .RequiresPrivilege(Privilege.controlserver)
                    .HandleWith(args => FoundHere(api, args))
                .EndSubCommand()
                .BeginSubCommand("testsite")
                    .WithDescription("Testing only (admin): spawn Fantasy Creatures orks near you and found a clan, plus one wild dragon. Creatures only act while a player is within 128 blocks.")
                    .RequiresPrivilege(Privilege.controlserver)
                    .WithArgs(parsers.OptionalInt("orks", 8), parsers.OptionalBool("dragon", "true"), parsers.OptionalInt("x", int.MinValue), parsers.OptionalInt("z", int.MinValue))
                    .HandleWith(args => TestSite(api, args))
                .EndSubCommand()
                .BeginSubCommand("disband")
                    .WithDescription("Disband an ork clan; its orks go wild again (admin)")
                    .RequiresPrivilege(Privilege.controlserver)
                    .WithArgs(parsers.Int("clanId"))
                    .HandleWith(args =>
                    {
                        var c = Clans.Get((int)args[0]);
                        if (c == null) return TextCommandResult.Error("No such clan.");
                        Clans.Disband(c);
                        return TextCommandResult.Success("Disbanded " + c.Name);
                    })
                .EndSubCommand()
                .BeginSubCommand("minds")
                    .WithDescription("List loaded dragons with minds: names, mates, food, young, hoards (admin)")
                    .RequiresPrivilege(Privilege.controlserver)
                    .HandleWith(_ => TextCommandResult.Success(Dragons.Describe()))
                .EndSubCommand()
                .BeginSubCommand("dragons")
                    .WithDescription("List your bonded dragons that are loaded")
                    .HandleWith(args => MyDragons(api, args))
                .EndSubCommand()
                .BeginSubCommand("seat")
                    .WithDescription("Adjust where you sit on the bonded dragon you're riding or looking at: up, forward, side (blocks)")
                    .WithArgs(parsers.Double("up"), parsers.Double("forward"), parsers.OptionalDouble("side", 0))
                    .HandleWith(args => Seat(args))
                .EndSubCommand();
        }

        /// <summary>
        /// Test tool, not gameplay: puts orks and a dragon where an admin is standing, because the game only spawns creatures
        /// near players and only runs their AI within 128 blocks of one.
        /// </summary>
        TextCommandResult TestSite(ICoreServerAPI api, TextCommandCallingArgs args)
        {
            int orks = Math.Max(0, (int)args[0]);
            bool dragon = (bool)args[1];
            int ax = (int)args[2], az = (int)args[3];
            var plr = args.Caller.Player?.Entity;
            Vec3d at;
            if (ax != int.MinValue && az != int.MinValue) at = new Vec3d(ax + 0.5, 0, az + 0.5);
            else if (plr != null) at = plr.Pos.XYZ;
            else { var sp = api.World.DefaultSpawnPosition; at = new Vec3d(sp.X, 0, sp.Z); }
            int dim = plr?.Pos.Dimension ?? 0;
            if (plr != null && ax == int.MinValue) return TextCommandResult.Success(SpawnTestSite(api, at, dim, orks, dragon));
            // From the console (or for a far spot): load the chunks first, spawn once they're in, and keep them loaded.
            Keeper.LoadThen(at, 2, () => SpawnTestSiteWhenGround(api, at, dim, orks, dragon, 0));
            return TextCommandResult.Success($"Loading the chunks around {at.X:0} {at.Z:0} (absolute block coordinates); the result goes to the server log. With no player online they stay alive only if KeepWorldAlive is on ({Keeper.Status}).");
        }

        /// <summary>
        /// Test tool, not gameplay: puts orks and a dragon at a spot, because the game only spawns creatures near players.
        /// </summary>
        /// <summary>
        /// 0.5.23: "loaded" can come before the column's height map is filled on a busy server (testkit08174: orks put at y=1 and
        /// the clan founded there). Wait for real ground under the ork spot, up to a minute, before spawning anything.
        /// </summary>
        void SpawnTestSiteWhenGround(ICoreServerAPI api, Vec3d at, int dim, int orks, bool dragon, int tries)
        {
            int gx = (int)(at.X + 20), gz = (int)at.Z;
            if (OrkClanSystem.SolidGroundY(api.World.BlockAccessor, gx, gz, dim) <= 2)
            {
                if (tries >= 30) { api.Logger.Warning("[wyrmbond] testsite at {0:0} {1:0}: no ground after 60 s (column not generated?); nothing spawned", at.X, at.Z); return; }
                api.Event.RegisterCallback(_ => SpawnTestSiteWhenGround(api, at, dim, orks, dragon, tries + 1), 2000);
                return;
            }
            string msg = SpawnTestSite(api, at, dim, orks, dragon);
            api.Logger.Notification("[wyrmbond] testsite at {0:0} {1:0}: {2}", at.X, at.Z, msg.Replace("\n", " "));
        }

        string SpawnTestSite(ICoreServerAPI api, Vec3d at, int dim, int orks, bool dragon)
        {
            var sb = new StringBuilder();
            EntityProperties Pick(List<string> globs) => api.World.EntityTypes.FirstOrDefault(t => Glob.MatchAny(globs, t.Code.ToString()) && !t.Code.Path.Contains("baby"));
            Entity SpawnAt(EntityProperties type, double dx, double dz)
            {
                int x = (int)(at.X + dx), z = (int)(at.Z + dz);
                int y = OrkClanSystem.SolidGroundY(api.World.BlockAccessor, x, z, dim) + 1;
                var e = api.World.ClassRegistry.CreateEntity(type);
                e.Pos.SetPos(x + 0.5, y, z + 0.5);
                e.Pos.Dimension = dim;
                e.PositionBeforeFalling.Set(e.Pos.X, e.Pos.Y, e.Pos.Z);
                api.World.SpawnEntity(e);
                return e;
            }
            if (orks > 0)
            {
                var type = Pick(Config.ClanOrkCodes);
                if (type == null) sb.AppendLine("No entity type matches ClanOrkCodes. Run /wyrmbond scan and fix the codes in ModConfig/wyrmbond.json.");
                else
                {
                    var spawned = new List<Entity>();
                    for (int i = 0; i < orks; i++)
                    {
                        double a = i * 2 * Math.PI / orks;
                        spawned.Add(SpawnAt(type, 20 + 3 * Math.Cos(a), 3 * Math.Sin(a)));
                    }
                    sb.AppendLine($"Spawned {orks} {type.Code} 20 blocks east.");
                    if (Config.EnableOrkClans)
                    {
                        var c = Clans.Found(spawned, null);
                        if (c != null) sb.AppendLine($"They founded {c.Name} (#{c.Id}) at {c.X:0} {c.Y:0} {c.Z:0}. Watch with /wyrmbond clans.");
                    }
                }
            }
            if (dragon)
            {
                var type = Pick(Config.TameableDragonCodes);
                if (type == null) sb.AppendLine("No entity type matches TameableDragonCodes. Run /wyrmbond scan.");
                else
                {
                    // 200 blocks out, in the direction farthest from the Holy Order's lands; its chunks are loaded first so
                    // it lands on the real surface (an unloaded column reads as height 0 and it spawned at bedrock).
                    var (ddx, ddz) = AwayFromOthers(api, at, 200);
                    var spot = new Vec3d(at.X + ddx, 0, at.Z + ddz);
                    Keeper.LoadThen(spot, 1, () =>
                    {
                        int x = (int)spot.X, z = (int)spot.Z;
                        int y = OrkClanSystem.SolidGroundY(api.World.BlockAccessor, x, z, dim);
                        if (y <= 2) { api.Logger.Warning("[wyrmbond] testsite: no ground found for the dragon at {0} {1}", x, z); return; }
                        var e = api.World.ClassRegistry.CreateEntity(type);
                        e.Pos.SetPos(x + 0.5, y + 1, z + 0.5);
                        e.Pos.Dimension = dim;
                        e.PositionBeforeFalling.Set(e.Pos.X, e.Pos.Y, e.Pos.Z);
                        api.World.SpawnEntity(e);
                        api.Logger.Notification("[wyrmbond] testsite: {0} spawned at {1} {2} {3}", type.Code, x, y + 1, z);
                    });
                    sb.AppendLine($"A {type.Code} will spawn 200 blocks away at {spot.X:0} {spot.Z:0} once its chunks load (see the log). It claims a lair on solid ground (/wyrmbond lairs, /wyrmbond minds).");
                }
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>Of 8 directions, the one whose point at this distance is farthest from any Holy Order land and other clans.</summary>
        (double dx, double dz) AwayFromOthers(ICoreServerAPI api, Vec3d at, double dist)
        {
            var others = new List<(double x, double z)>();
            if (api.ObjectCache.TryGetValue("holyorder.territories", out var t) && t is List<double[]> lands)
                foreach (var l in lands) others.Add((l[0], l[1]));
            foreach (var c in Clans.Clans) others.Add((c.X, c.Z));
            (double, double) best = (dist, 0); double bestD = -1;
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4, dx = Math.Cos(a) * dist, dz = Math.Sin(a) * dist;
                double nearest = others.Count == 0 ? 0 : others.Min(o => (o.x - at.X - dx) * (o.x - at.X - dx) + (o.z - at.Z - dz) * (o.z - at.Z - dz));
                if (nearest > bestD) { bestD = nearest; best = (dx, dz); }
            }
            return best;
        }

        TextCommandResult FoundHere(ICoreServerAPI api, TextCommandCallingArgs args)
        {
            if (!Config.EnableOrkClans) return TextCommandResult.Error("Ork clans are switched off (EnableOrkClans).");
            var plr = args.Caller.Player?.Entity;
            if (plr == null) return TextCommandResult.Error("Players only.");
            var orks = api.World.GetEntitiesAround(plr.Pos.XYZ, 32, 16, e => e.Alive && !OrkClanSystem.IsClansman(e) && Glob.MatchAny(Config.ClanOrkCodes, e.Code.ToString())).ToList();
            if (orks.Count == 0) return TextCommandResult.Error("No wild orks within 32 blocks.");
            var c = Clans.Found(orks, null);
            if (c == null) return TextCommandResult.Error("No ground under the orks (chunk not loaded?); no clan founded.");
            return TextCommandResult.Success($"{c.Name} (#{c.Id}) founded by {orks.Count} orks at {c.X:0} {c.Y:0} {c.Z:0}.");
        }

        TextCommandResult Scan(ICoreServerAPI api)
        {
            var sb = new StringBuilder();
            var fcTypes = api.World.EntityTypes.Where(t => t.Code.Domain == "fantasycreatures").Select(t => t.Code.ToString()).OrderBy(s => s).ToList();
            sb.AppendLine($"Fantasy Creatures entity types ({fcTypes.Count}): " + string.Join(", ", fcTypes));
            sb.AppendLine("Wyrmbond added:");
            foreach (var line in injectionReport) sb.AppendLine("  " + line);
            if (injectionReport.Count == 0) sb.AppendLine("  nothing. Check the code globs in ModConfig/wyrmbond.json against the list above.");
            return TextCommandResult.Success(sb.ToString());
        }

        TextCommandResult MyDragons(ICoreServerAPI api, TextCommandCallingArgs args)
        {
            var uid = args.Caller.Player?.PlayerUID;
            if (uid == null) return TextCommandResult.Error("Players only.");
            var mine = api.World.LoadedEntities.Values
                .Where(e => e.WatchedAttributes.GetString("wyrmbondOwnerUid") == uid && e.Alive)
                .Select(e => $"{e.GetName()} at {e.Pos.X:0} {e.Pos.Y:0} {e.Pos.Z:0}").ToList();
            return TextCommandResult.Success(mine.Count == 0 ? "No bonded dragons loaded near the world's players." : string.Join("\n", mine));
        }

        TextCommandResult Seat(TextCommandCallingArgs args)
        {
            var plr = args.Caller.Player as IServerPlayer;
            if (plr == null) return TextCommandResult.Error("Players only.");
            var e = plr.Entity.MountedOn?.Entity ?? plr.CurrentEntitySelection?.Entity;
            var m = e?.GetBehavior<EntityBehaviorWyrmMount>();
            if (m == null) return TextCommandResult.Error("Ride or look at your bonded dragon first.");
            if (!m.IsOwner(plr)) return TextCommandResult.Error("That dragon isn't bonded to you.");
            double up = (double)args[0], fwd = (double)args[1], side = (double)args[2];
            if (Math.Abs(up) > 8 || Math.Abs(fwd) > 8 || Math.Abs(side) > 8) return TextCommandResult.Error("Keep values within 8 blocks.");
            m.SetSeat(up, fwd, side);
            return TextCommandResult.Success($"Seat set to up {up}, forward {fwd}, side {side}.");
        }
    }

    [ProtoBuf.ProtoContract(ImplicitFields = ProtoBuf.ImplicitFields.AllPublic)]
    public class ConfigPacket
    {
        public string Json;
    }

    /// <summary>Server-side on players: remembers who last hurt them, so a wing-oath dragon knows whom to fight.</summary>
    public class EntityBehaviorAttackerMemory : EntityBehavior
    {
        public const string Code = "wyrmbond.attackermemory";
        public EntityBehaviorAttackerMemory(Entity entity) : base(entity) { }

        public override void OnEntityReceiveDamage(DamageSource damageSource, ref float damage)
        {
            var src = damageSource.GetCauseEntity();
            if (src == null || src == entity) return;
            entity.Attributes.SetLong("wyrmbondLastAttacker", src.EntityId);
            entity.Attributes.SetLong("wyrmbondLastAttackedAt", entity.World.ElapsedMilliseconds);
        }

        public override string PropertyName() => Code;
    }
}
