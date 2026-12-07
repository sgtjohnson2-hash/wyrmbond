using System;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace Wyrmbond.Mod.Systems
{
    /// <summary>
    /// Real item piles on the ground (vanilla ground storage), placed the way the game itself places them in code
    /// (see BEClayForm). Only items the game lets players pile can be piled.
    /// </summary>
    public static class Piles
    {
        public static bool CanPile(ItemStack s) => s?.Collectible?.GetBehavior<CollectibleBehaviorGroundStorable>()?.StorageProps != null;

        static bool SlotPerItem(EnumGroundStorageLayout l) => l is EnumGroundStorageLayout.Quadrants or EnumGroundStorageLayout.Halves or EnumGroundStorageLayout.WallHalves;

        /// <summary>Room left in an existing pile at pos for this stack, or -1 if there's no matching pile there.</summary>
        public static int RoomIn(IWorldAccessor world, BlockPos pos, ItemStack s)
        {
            if (world.BlockAccessor.GetBlockEntity(pos) is not BlockEntityGroundStorage gs || gs.StorageProps == null) return -1;
            var first = gs.Inventory.FirstNonEmptySlot?.Itemstack;
            if (first == null || !first.Equals(world, s, GlobalConstants.IgnoredStackAttributes)) return -1;
            return Math.Max(0, gs.Capacity - gs.TotalStackSize);
        }

        /// <summary>Puts as much of the stack as fits into the pile at pos (creating one in air on solid ground). Returns how many went in.</summary>
        public static int Put(IWorldAccessor world, BlockPos pos, ItemStack s)
        {
            if (!CanPile(s) || s.StackSize <= 0) return 0;
            var ba = world.BlockAccessor;
            var gs = ba.GetBlockEntity(pos) as BlockEntityGroundStorage;
            if (gs == null)
            {
                if (ba.GetBlock(pos).Replaceable < 6000 || !ba.GetBlock(pos.DownCopy()).SideSolid[BlockFacing.UP.Index]) return 0;
                var block = world.GetBlock(new AssetLocation("groundstorage"));
                if (block == null) return 0;
                ba.SetBlock(block.BlockId, pos);
                gs = ba.GetBlockEntity(pos) as BlockEntityGroundStorage;
                if (gs == null) return 0;
                gs.DetermineStorageProperties(new DummySlot(s.Clone()));
                if (gs.StorageProps == null) { ba.SetBlock(0, pos); return 0; }
            }
            else if (RoomIn(world, pos, s) <= 0) return 0;

            int room = gs.Capacity - gs.TotalStackSize;
            int n = Math.Min(room, s.StackSize);
            if (n <= 0) return 0;
            if (SlotPerItem(gs.StorageProps.Layout))
            {
                int put = 0;
                for (int i = 0; i < gs.Inventory.Count && put < n; i++)
                {
                    if (!gs.Inventory[i].Empty) continue;
                    var one = s.Clone(); one.StackSize = 1;
                    gs.Inventory[i].Itemstack = one;
                    gs.Inventory[i].MarkDirty();
                    put++;
                }
                n = put;
            }
            else
            {
                var slot = gs.Inventory[0];
                if (slot.Empty) { var st = s.Clone(); st.StackSize = n; slot.Itemstack = st; }
                else slot.Itemstack.StackSize += n;
                slot.MarkDirty();
            }
            gs.MarkDirty(true);
            ba.TriggerNeighbourBlockUpdate(pos);
            return n;
        }

        /// <summary>Takes up to n of an item (by code glob) out of the pile at pos. Returns the stack taken, or null.</summary>
        public static ItemStack Take(IWorldAccessor world, BlockPos pos, System.Func<ItemStack, bool> match, int n)
        {
            if (world.BlockAccessor.GetBlockEntity(pos) is not BlockEntityGroundStorage gs) return null;
            ItemStack got = null;
            for (int i = 0; i < gs.Inventory.Count && (got?.StackSize ?? 0) < n; i++)
            {
                var slot = gs.Inventory[i];
                if (slot.Empty || !match(slot.Itemstack)) continue;
                if (got != null && !got.Equals(world, slot.Itemstack, GlobalConstants.IgnoredStackAttributes)) continue;
                var taken = slot.TakeOut(n - (got?.StackSize ?? 0));
                slot.MarkDirty();
                if (got == null) got = taken; else got.StackSize += taken.StackSize;
            }
            if (gs.Inventory.Empty) world.BlockAccessor.SetBlock(0, pos);
            else gs.MarkDirty(true);
            return got;
        }

        /// <summary>The stack in a pile, for counting.</summary>
        public static ItemStack Contents(IWorldAccessor world, BlockPos pos, out int total)
        {
            total = 0;
            if (world.BlockAccessor.GetBlockEntity(pos) is not BlockEntityGroundStorage gs) return null;
            total = gs.TotalStackSize;
            return gs.Inventory.FirstNonEmptySlot?.Itemstack;
        }
    }
}
