using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Wyrmbond.Core;

namespace Wyrmbond.Mod.Crafting
{
    /// <summary>
    /// What a working ork carries: a few real item stacks, saved on the entity (server attributes) and spilled where it dies.
    /// </summary>
    public class OrkPack
    {
        public const string Key = "wyrmbondPack";
        public const int Size = 10;
        static readonly ConditionalWeakTable<Entity, OrkPack> Cache = new();
        readonly Entity e;
        public readonly ItemSlot[] Slots = new ItemSlot[Size];

        OrkPack(Entity e)
        {
            this.e = e;
            var t = e.Attributes.GetTreeAttribute(Key);
            for (int i = 0; i < Size; i++)
            {
                var st = t?.GetItemstack("s" + i);
                st?.ResolveBlockOrItem(e.World);
                Slots[i] = new DummySlot(st?.Collectible != null ? st : null);
            }
        }

        public static OrkPack Of(Entity e) => Cache.GetValue(e, x => new OrkPack(x));

        public void Save()
        {
            var t = new TreeAttribute();
            for (int i = 0; i < Size; i++) if (!Slots[i].Empty) t.SetItemstack("s" + i, Slots[i].Itemstack);
            e.Attributes[Key] = t;
        }

        public static bool Matches(ItemStack s, string glob) => s?.Collectible?.Code != null && Glob.Match(glob, s.Collectible.Code.ToString());

        public ItemSlot Find(string glob) => Slots.FirstOrDefault(s => !s.Empty && Matches(s.Itemstack, glob));
        public int Count(string glob) => Slots.Where(s => !s.Empty && Matches(s.Itemstack, glob)).Sum(s => s.StackSize);
        public bool Empty => Slots.All(s => s.Empty);
        public int FreeSlots => Slots.Count(s => s.Empty);

        public List<ItemStack> Take(string glob, int n)
        {
            var got = new List<ItemStack>();
            foreach (var s in Slots)
            {
                if (n <= 0) break;
                if (s.Empty || !Matches(s.Itemstack, glob)) continue;
                var t = s.TakeOut(System.Math.Min(n, s.StackSize));
                n -= t.StackSize;
                got.Add(t);
            }
            Save();
            return got;
        }

        /// <summary>Puts a stack in; returns what didn't fit (null if all did).</summary>
        public ItemStack Give(ItemStack st)
        {
            if (st == null || st.StackSize <= 0) return null;
            foreach (var s in Slots)
            {
                if (s.Empty || !s.Itemstack.Equals(e.World, st, GlobalConstants.IgnoredStackAttributes)) continue;
                int room = s.Itemstack.Collectible.MaxStackSize - s.StackSize;
                int n = System.Math.Min(room, st.StackSize);
                if (n <= 0) continue;
                s.Itemstack.StackSize += n;
                st.StackSize -= n;
                if (st.StackSize <= 0) { Save(); return null; }
            }
            foreach (var s in Slots)
            {
                if (!s.Empty) continue;
                s.Itemstack = st;
                Save();
                return null;
            }
            Save();
            return st;
        }

        public IEnumerable<ItemStack> All() => Slots.Where(s => !s.Empty).Select(s => s.Itemstack);

        public void Spill()
        {
            foreach (var s in Slots)
            {
                if (s.Empty) continue;
                e.World.SpawnItemEntity(s.Itemstack, e.Pos.XYZ);
                s.Itemstack = null;
            }
            Save();
        }
    }
}
