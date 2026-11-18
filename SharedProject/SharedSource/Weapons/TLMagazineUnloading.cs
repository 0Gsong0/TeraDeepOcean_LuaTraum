using Barotrauma.Networking;
using System;
using System.Collections.Generic;
using System.Text;
#if CLIENT
using Microsoft.Xna.Framework;
#endif

namespace TeraDeepOcean
{
    /// <summary>提交弹匣实体、点击时可见的匣顶弹种，以及是否退全部。</summary>
    [NetworkSerialize]
    internal readonly record struct TLMagazineUnloadRequest(ushort MagazineId, Identifier ExpectedTop, bool UnloadAll) : INetSerializableStruct;
    [NetworkSerialize]
    internal readonly record struct TLMagazineUnloadRejected(string Reason) : INetSerializableStruct;
    internal static class TLMagazineUnloading
    {
        private const string NoSpace = "物品栏放不下这次退出的弹药。";
        // 记录已有散弹堆提交前后的发数，失败时用 Before 恢复。
        private readonly record struct StackChange(TLAmmoStackComponent Stack, int Before, int After);
        // 每条计划对应普通物品栏中一个已预留的空格。
        private readonly record struct NewStack(ItemPrefab Prefab, int Slot, int Count);
        /// <summary>在网络消息编号注册后调用一次。</summary>
        internal static void RegisterHandlers()
        {
#if SERVER
            Plugin.Network.RegisterHandler<TLNetworkHeader, TLMagazineUnloadRequest>(
                TLNetworkHeader.MagazineUnloadRequest, OnServerRequest);
#elif CLIENT
        Plugin.Network.RegisterHandler<TLNetworkHeader, TLMagazineUnloadRejected>(
            TLNetworkHeader.MagazineUnloadRejected, reply => ShowRejection(reply.Reason));
#endif
        }
#if SERVER
        /// <summary>从发包连接取得实际操作角色，失败时把原因发回该连接。</summary>
        private static void OnServerRequest(TLMagazineUnloadRequest request, Client sender)
        {
            if (sender is { InGame: true, NeedsMidRoundSync: false, Character: { } player } &&
                TryUnload(player, request) is { } reason)
            {
                Plugin.Network.SendToClient(sender, TLNetworkHeader.MagazineUnloadRejected,
                    new TLMagazineUnloadRejected(reason));
            }
        }
#elif CLIENT
        /// <summary>单机直接执行，联机向服务器提交请求。</summary>
        internal static void Request(Character player, TLMagazineUnloadRequest request)
        {
            if (GameMain.Client is { connected: true })
            {
                Plugin.Network.Send(TLNetworkHeader.MagazineUnloadRequest, request);
            }
            else if (GameMain.NetworkMember is null && TryUnload(player, request) is { } reason)
            {
                ShowRejection(reason);
            }
        }
        /// <summary>在原版 HUD 上显示本次退弹被拒绝的原因。</summary>
        private static void ShowRejection(string reason) => GUI.AddMessage(reason, Color.OrangeRed, playSound: false);
#endif
        /// <summary>规划并提交退弹。成功返回 null，拒绝时返回原因。</summary>
        private static string? TryUnload(Character player, TLMagazineUnloadRequest request)
        {
            if (GameMain.NetworkMember is { IsClient: true } ||
                GameMain.GameSession is not { IsRunning: true, RoundEnding: false } ||
                Entity.Spawner is not { Removed: false } spawner ||
                player.Removed || player.IsIncapacitated || player.Stun > 0f ||
                player.Inventory is not { } inventory ||
                Entity.FindEntityByID(request.MagazineId) is not Item item ||
                item.Removed || item.IsInRemoveQueue || item.ParentInventory != inventory ||
                !player.HeldItems.Contains(item) || !player.CanInteractWith(item) ||
                item.GetComponent<TLMagazineComponent>() is not { } magazine)
            {
                return "请把弹匣拿在手里再退弹。";
            }
            if (magazine.TopAmmoType.IsEmpty) { return "弹匣已空。"; }
            if (magazine.TopAmmoType != request.ExpectedTop)
            {
                return "匣顶弹种已改变，请重试。";
            }
            // 保留原始弹序供提交时校验。remaining 只用于计算各弹种需要的空间。
            Identifier[] rounds = magazine.CopyRoundsToUnload(request.UnloadAll);
            var remaining = rounds.GroupBy(type => type).ToDictionary(group => group.Key, group => group.Count());
            var changes = new List<StackChange>();
            var newStacks = new List<NewStack>();
            var emptySlots = new Queue<int>();
            // 先填有余量的同弹种堆。当前散弹预制体每个格子最多占一个物品。
            for (int slot = 0; slot < inventory.Capacity; slot++)
            {
                if (inventory.SlotTypes[slot] != InvSlotType.Any) { continue; }

                if (inventory.IsSlotEmpty(slot))
                {
                    // 原版生成消息用一个字节写格号，255 表示未指定格子。
                    if (slot < byte.MaxValue) { emptySlots.Enqueue(slot); }
                    continue;
                }

                if (inventory.GetItemAt(slot) is not Item stackItem ||
                    stackItem.ParentInventory != inventory ||
                    stackItem.Removed || stackItem.IsInRemoveQueue ||
                    stackItem.GetComponent<TLAmmoStackComponent>() is not { } stack ||
                    !remaining.TryGetValue(stack.AmmoType, out int needed) || needed == 0)
                {
                    continue;
                }

                int added = Math.Min(needed, stack.Capacity - stack.RoundCount);
                if (added <= 0) { continue; }

                changes.Add(new StackChange(stack, stack.RoundCount, stack.RoundCount + added));
                remaining[stack.AmmoType] = needed - added;
            }
            // 各弹种共用一份空格队列，每个空格只分给一个新堆。
            foreach (var (type, unplaced) in remaining)
            {
                if (unplaced == 0) { continue; }

                if (!ItemPrefab.Prefabs.TryGet(type, out ItemPrefab? prefab) ||
                    prefab.ConfigElement.GetChildElement(nameof(TLAmmoStackComponent)) is not { } config)
                {
                    return "有弹种缺少有效的散弹预制体。";
                }

                int capacity = TLAmmoStackComponent.ReadCapacity(config);
                for (int left = unplaced; left > 0;)
                {
                    if (!emptySlots.TryDequeue(out int slot)) { return NoSpace; }

                    int count = Math.Min(left, capacity);
                    newStacks.Add(new NewStack(prefab, slot, count));
                    left -= count;
                }
            }
            // 容量已足够。先暂放新堆，再修改旧堆，最后才从弹匣删除弹序。
            var created = new List<Item>(newStacks.Count);
            int changedCount = 0;
            bool committed = false;
            try
            {
                foreach (NewStack plan in newStacks)
                {
                    var loose = new Item(plan.Prefab, player.Position, player.Submarine);
                    created.Add(loose);

                    if (loose.GetComponent<TLAmmoStackComponent>() is not { } stack ||
                        !stack.TrySetRoundCount(plan.Count, synchronize: false) ||
                        !inventory.IsSlotEmpty(plan.Slot) ||
                        !inventory.TryPutItem(loose, plan.Slot, allowSwapping: false,
                            allowCombine: false, user: player, createNetworkEvent: false,
                            triggerOnInsertedEffects: false) ||
                        loose.ParentInventory != inventory || inventory.GetItemAt(plan.Slot) != loose)
                    {
                        return "无法把退出的弹药放入普通物品栏。";
                    }
                }

                foreach (StackChange change in changes)
                {
                    if (change.Stack.Item.ParentInventory != inventory ||
                        change.Stack.RoundCount != change.Before ||
                        !change.Stack.TrySetRoundCount(change.After, synchronize: false))
                    {
                        return "目标散弹堆已改变，请重试。";
                    }

                    changedCount++;
                }

                if (!magazine.TryCommitUnload(rounds, request.UnloadAll))
                {
                    return "弹匣状态已改变，请重试。";
                }

                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    // 撤销尚未同步的数量变动，并移除尚未发布的新堆。
                    for (int i = changedCount - 1; i >= 0; i--)
                    {
                        StackChange change = changes[i];
                        change.Stack.TrySetRoundCount(change.Before, synchronize: false);
                    }

                    foreach (Item loose in created)
                    {
                        if (!loose.Removed) { loose.Remove(); }
                    }
                }
            }
#if SERVER
            foreach (Item loose in created)
            {
                // 生成事件携带目标槽位。现有 TLAmmoStackSync 紧接着发送新堆的发数。
                spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(loose));
            }

            foreach (StackChange change in changes)
            {
                change.Stack.QueueRoundCountSync();
            }
#endif
            magazine.SyncAmmoState();
            return null;
        }
    }
    public sealed partial class TLMagazineComponent
    {
        /// <summary>复制这次要退的弹药，保留匣底到匣顶的顺序。调用前已检查非空。</summary>
        internal Identifier[] CopyRoundsToUnload(bool all) => all ? rounds.ToArray() : new[] { rounds[^1] };

        /// <summary>确认待退弹序仍匹配，再从匣顶一次移除。</summary>
        internal bool TryCommitUnload(Identifier[] expected, bool all)
        {
            int start = rounds.Count - expected.Length;
            if (!CanChangeContents() || expected.Length == 0 || start < 0 || (all && start != 0))
            {
                return false;
            }

            for (int i = 0; i < expected.Length; i++)
            {
                if (rounds[start + i] != expected[i]) { return false; }
            }

            // 调用方在整个转移提交后同步匣顶。
            rounds.RemoveRange(start, expected.Length);
            return true;
        }
    }
}
