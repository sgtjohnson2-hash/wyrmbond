using System;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Wyrmbond.Core;

namespace Wyrmbond.Mod.Behaviors
{
    /// <summary>
    /// Dragon speech. Lines live in lang/en.json as wyrmbond:say-{topic}-{attitude}-{n} (falling back to -any-), so a server
    /// can rewrite them. Spoken aloud: everyone within speech range hears it, in The BASICs proximity chat tab when that mod
    /// is installed (The BASICs has no API for non-player speakers yet), else in general chat.
    /// </summary>
    public static class DragonVoice
    {
        static int? proximityGroup;
        static bool looked;

        public static string Line(string topic, Attitude att, Random rand, string dragonName, string playerName, EntityBehaviorDragonMind mind)
        {
            string a = att.ToString().ToLowerInvariant();
            string key = Pick($"wyrmbond:say-{topic}-{a}-", rand) ?? Pick($"wyrmbond:say-{topic}-any-", rand);
            if (key == null) return null;
            string mate = mind?.Mind.MateName ?? "";
            string first = dragonName?.Split(' ')[0] ?? "";
            return Lang.Get(key, dragonName, playerName, mate, mind?.HoardCount ?? 0, first);
        }

        static string Pick(string prefix, Random rand)
        {
            int n = 0;
            while (n < 9 && Lang.HasTranslation(prefix + (n + 1), false, false)) n++;
            return n == 0 ? null : prefix + (rand.Next(n) + 1);
        }

        static int ChatGroup(ICoreServerAPI sapi)
        {
            if (!looked)
            {
                looked = true;
                try
                {
                    var sys = sapi.ModLoader.Systems.FirstOrDefault(s => s.GetType().Name == "RPProximityChatSystem");
                    var prop = sys?.GetType().GetProperty("ProximityChatGroupId");
                    if (prop?.GetValue(sys) is int g) proximityGroup = g;
                }
                catch { proximityGroup = null; }
            }
            return proximityGroup ?? GlobalConstants.GeneralChatGroup;
        }

        public static void Speak(ICoreServerAPI sapi, Entity speaker, string name, string line, double range)
        {
            string msg = $"<strong>{name}</strong>: {line}";
            int group = ChatGroup(sapi);
            foreach (var p in sapi.World.AllOnlinePlayers)
            {
                if (p is not IServerPlayer sp || sp.Entity == null || sp.Entity.Pos.Dimension != speaker.Pos.Dimension) continue;
                if (sp.Entity.Pos.DistanceTo(speaker.Pos) > range) continue;
                sp.SendMessage(group, msg, EnumChatType.OthersMessage);
            }
        }
    }
}
