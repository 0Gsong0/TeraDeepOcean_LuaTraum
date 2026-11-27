using Barotrauma.Items.Components;
using System;
using System.Collections.Generic;
using System.Text;

namespace TeraDeepOcean
{
    /// <summary>接管拖到随身弹匣上的散弹，自动持匣并逐发装填。</summary>
    internal static class TLMagazineHandLoading
    {
        // 原版会在普通格里寻找可堆叠的位置或空位。
        private static readonly InvSlotType[] StorageSlots = { InvSlotType.Any };
        // 每个角色最多保有一项装填任务。
        private static readonly List<LoadJob> Jobs = new();
        /// <summary>记录装填期间需要持续校验的物品、槽位和计时。</summary>
        /// <summary>记录装填期间需要持续校验的物品、槽位和计时。</summary>
        private sealed record LoadJob(
            Character Player,
            CharacterInventory PlayerInventory,
            TLAmmoStackComponent Source,
            Inventory SourceInventory,
            TLMagazineComponent Magazine,
            InvSlotType HoldingHand,
            InvSlotType LoadingHand)
        {
            // 本次任务还需要压入多少发。
            public int RoundsLeft;

            // 当前这一发的完整耗时，开始这一发时按技能计算。
            public float CycleDuration;

            // 当前这一发剩余的时间。
            public float TimeLeft;

            // 后续循环先从压下位置收回空手，再准备下一发。
            public bool RecoverAtCycleStart;
        }
        /// <summary>拖放通过原有校验后，自动装备自己的弹匣并开始计时。</summary>
        internal static bool TryBegin(Character player, TLAmmoStackComponent source, TLMagazineComponent magazine, int requestedCount)
        {
            Item magazineItem = magazine.Item;
            // 弹种不兼容或弹匣已满时，直接结束这次拖放，手上物品留在原位。
            if (player.Inventory is not { } inventory ||
                magazineItem.ParentInventory != inventory ||
                source.Item.ParentInventory is not { } sourceInventory ||
                !CanUseHands(player) ||
                TLMagazineUnloading.IsUnloading(player) ||
                TLMagazineUnloading.IsUnloading(magazine) ||
                requestedCount <= 0 ||
                requestedCount > source.RoundCount ||
                !magazine.Accepts(source.AmmoType) ||
                magazine.FreeSpace <= 0)
            {
                return false;
            }
            if (!TryEquipMagazine(player, inventory, magazineItem,out InvSlotType holdingHand, out InvSlotType loadingHand))
            {
                return false;
            }
            // 新的有效拖放替换当前任务。此前已压入的弹药已经结算。
            for (int i = Jobs.Count - 1; i >= 0; i--)
            {
                if (Jobs[i].Player == player) { RemoveJobAt(i); }
            }
            // duration 根据开始压弹时的技能值计算。
            float duration = TLLoadingSkill.GetRoundDuration(player);
            Jobs.Add(new LoadJob(player, inventory, source, sourceInventory, magazine, holdingHand, loadingHand)
            {
                RoundsLeft = Math.Min(requestedCount, magazine.FreeSpace),
                CycleDuration = duration,
                TimeLeft = duration
            });
            // 开始装填时发送姿势快照，客户端在首发入匣之前就能开始动作。
            magazine.SyncAmmoState();
            return true;
        }
        /// <summary>单机和服务器推进计时。每次计时完成只转移一发。</summary>
        internal static void Update(float deltaTime)
        {
            if (Jobs.Count == 0) { return; }
            if (GameMain.NetworkMember is { IsClient: true } ||
            GameMain.GameSession is not { IsRunning: true, RoundEnding: false } ||
            Entity.Spawner is not { Removed: false } spawner)
            {
                Clear();
                return;
            }
            // 倒序遍历，直接移除完成或中断的任务。
            for (int i = Jobs.Count - 1; i >= 0; i--)
            {
                LoadJob job = Jobs[i];
                Item sourceItem = job.Source.Item;
                Item magazineItem = job.Magazine.Item;
                // 每帧检查持握。收起弹匣、占用空手或移走散弹都会中断。
                if (!CanUseHands(job.Player) ||
                    job.Player.Inventory != job.PlayerInventory ||
                    magazineItem.Removed || magazineItem.IsInRemoveQueue ||
                    magazineItem.ParentInventory != job.PlayerInventory ||
                    !magazineItem.CanBeUnheld || !job.Player.CanInteractWith(magazineItem) ||
                    job.PlayerInventory.GetItemInLimbSlot(job.HoldingHand) != magazineItem ||
                    job.PlayerInventory.GetItemInLimbSlot(job.LoadingHand) is not null ||
                    sourceItem.Removed || sourceItem.IsInRemoveQueue ||
                    sourceItem.ParentInventory != job.SourceInventory ||
                    !job.Player.CanInteractWith(sourceItem) ||
                    job.Source.RoundCount <= 0 ||
                    job.Magazine.FreeSpace <= 0)
                {
                    RemoveJobAt(i);
                    continue;
                }
                job.TimeLeft -= deltaTime;
                if (job.TimeLeft > 0f) { continue; }
                // 先提交实际弹药转移。失败时结束任务。
                if (!TLMagazineLoading.TryLoad(job.Source, job.Magazine, 1, spawner))
                {
                    RemoveJobAt(i);
                    continue;
                }
                // 转移成功后获得训练进度。
                TLLoadingSkill.OnRoundLoaded(job.Player);
                // 这一发已经成功入匣，单机播放音效，服务器通知客户端播放。
                TLMagazineLoadingSound.NotifyRoundTransferred(job.Magazine, job.Player, isLoading: true);
                // 扣除本次任务剩余的待装发数。
                job.RoundsLeft--;
                if (job.RoundsLeft == 0)
                {
                    RemoveJobAt(i);
                    continue;
                }
                // 下一发使用成长后的技能重新计算耗时。
                job.CycleDuration = TLLoadingSkill.GetRoundDuration(job.Player);
                job.TimeLeft = job.CycleDuration;
                job.RecoverAtCycleStart = true;
            }
        }
        /// <summary>从现有任务读取姿势进度，供权威端 IK 和弹匣状态同步共用。</summary>
        internal static TLMagazineLoadingPose? GetLoadingPose(TLMagazineComponent magazine)
        {
            foreach (LoadJob job in Jobs)
            {
                if (job.Magazine != magazine) { continue; }

                // 使用当前这一发的实际耗时，IK 就会跟随技能变化调整速度。
                return new TLMagazineLoadingPose(
                    job.Player.ID,
                    job.LoadingHand == InvSlotType.LeftHand,
                    job.RecoverAtCycleStart,
                    job.CycleDuration,
                    Math.Clamp(job.TimeLeft, 0f, job.CycleDuration));
            }
            return null;
        }
        /// <summary>权威端检查角色是否正在压弹，供退弹互斥校验使用。</summary>
        internal static bool IsLoading(Character player) => Jobs.Exists(job => job.Player == player);

        /// <summary>取消该角色在指定弹匣上的压弹，已完成的发数保留。</summary>
        internal static void Cancel(Character player, ushort magazineId)
        {
            for (int i = Jobs.Count - 1; i >= 0; i--)
            {
                if (Jobs[i].Player == player && Jobs[i].Magazine.Item.ID == magazineId)
                {
                    RemoveJobAt(i);
                }
            }
        }
        /// <summary>完成或取消任务，并同步停止状态，让空手结束压弹动作。</summary>
        private static void RemoveJobAt(int index)
        {
            TLMagazineComponent magazine = Jobs[index].Magazine;
            Jobs.RemoveAt(index);
            if (!magazine.Item.Removed && !magazine.Item.IsInRemoveQueue)
            {
                magazine.SyncAmmoState();
            }
        }
        /// <summary>回合结束或插件卸载时丢弃未完成的计时任务。</summary>
        internal static void Clear()
        {
            Jobs.Clear();
            TLMagazineLoadingIk.Clear();
        }
        /// <summary>检查角色能否交互，以及左右手是否仍可用于装填。</summary>
        internal static bool CanUseHands(Character player) =>
            !player.Removed &&
            !player.IsDead &&
            !player.IsIncapacitated &&
            player.Stun <= 0f &&
            player.CanInteract &&
            !player.IsHandcuffed &&
            player.AnimController.GetLimb(LimbType.LeftHand) is not null &&
            player.AnimController.GetLimb(LimbType.RightHand) is not null;
        /// <summary>空手可以使用。手持物品必须允许交互和脱手，才能自动收纳或丢下。</summary>
        private static bool CanMoveHeldItem(Character player, Item? item) =>
            item is null ||
            (!item.Removed &&
             !item.IsInRemoveQueue &&
             item.CanBeUnheld &&
             item.IsInteractable(player) &&
             player.CanInteractWith(item));
        /// <summary>把弹匣装备到一只手，并为另一只手腾出空间。</summary>
        private static bool TryEquipMagazine(Character player,CharacterInventory inventory,Item magazine,out InvSlotType holdingHand,out InvSlotType loadingHand)
        {
            holdingHand = InvSlotType.RightHand;
            loadingHand = InvSlotType.LeftHand;
            if (inventory.FindLimbSlot(holdingHand) < 0 ||
            inventory.FindLimbSlot(loadingHand) < 0 ||
            magazine.GetComponent<Holdable>() is not { } holdable)
            {
                return false;
            }
            Item? right = inventory.GetItemInLimbSlot(InvSlotType.RightHand);
            Item? left = inventory.GetItemInLimbSlot(InvSlotType.LeftHand);
            // 两只手都通过检查后，才允许调用 RemoveItem、TryPutItem 或 Drop。
            if (!CanMoveHeldItem(player, right) || !CanMoveHeldItem(player, left))
            {
                return false;
            }
            // 优先保留弹匣当前所在的手，其次选空手，最后默认右手。
            if (right != magazine && (left == magazine || (right is not null && left is null)))
            {
                (holdingHand, loadingHand) = (loadingHand, holdingHand);
            }
            if (!holdable.AllowedSlots.Contains(holdingHand))
            {
                if (!holdable.AllowedSlots.Contains(loadingHand)) { return false; }
                (holdingHand, loadingHand) = (loadingHand, holdingHand);
            }
            // blocker 是暂时挡住持匣手的物品。双手武器也只移开一次。
            Item? blocker = inventory.GetItemInLimbSlot(holdingHand);
            if (blocker == magazine) { blocker = null; }
            // 记录原槽位，装备失败时恢复。先腾出弹匣原来的普通格，
            // 这样物品栏满时也能用这个格子收纳一件原先拿在手上的物品。
            List<int> magazineSlots = inventory.FindIndices(magazine);
            List<int>? blockerSlots = blocker is null ? null : inventory.FindIndices(blocker);
            inventory.RemoveItem(magazine);
            if (blocker is not null) { inventory.RemoveItem(blocker); }
            if (!inventory.TryPutItem(magazine, player, new[] { holdingHand }, createNetworkEvent: false) ||
            inventory.GetItemInLimbSlot(holdingHand) != magazine)
            {
                inventory.RemoveItem(magazine);
                RestoreSlots(player, inventory, magazine, magazineSlots);
                if (blocker is not null && blockerSlots is not null)
                {
                    RestoreSlots(player, inventory, blocker, blockerSlots);
                }
                inventory.CreateNetworkEvent();
                return false;
            }
            // 确认弹匣已经拿在手上，再处理被替换的手持物品。
            if (blocker is not null) { StoreOrDrop(player, inventory, blocker); }
            if (inventory.GetItemInLimbSlot(loadingHand) is { } otherItem)
            {
                StoreOrDrop(player, inventory, otherItem);
            }

            // 将最终手部和普通格状态一起交给原版同步。
            inventory.CreateNetworkEvent();
            return true;
        }
        /// <summary>尝试收进角色普通物品栏，放不下时按原版方式丢到角色脚边。</summary>
        private static void StoreOrDrop(Character player, CharacterInventory inventory, Item item)
        {
            if (inventory.TryPutItem(item, player, StorageSlots, createNetworkEvent: false))
            {
                return;
            }

            item.Drop(player, createNetworkEvent: false);
            // 暂时移出过物品栏的物品也要及时同步落地坐标。
            item.PositionUpdateInterval = 0f;
        }
        /// <summary>换装失败时恢复本次暂时移开的物品及其原有装备位置。</summary>
        private static void RestoreSlots(
            Character player, CharacterInventory inventory, Item item, List<int> originalSlots)
        {
            bool wasEquipped = false;
            foreach (int slot in originalSlots)
            {
                inventory.ForceToSlot(item, slot);
                wasEquipped |= inventory.SlotTypes[slot] != InvSlotType.Any;
            }

            if (wasEquipped) { item.Equip(player, disableEquipEffects: true); }
        }
    }
}
