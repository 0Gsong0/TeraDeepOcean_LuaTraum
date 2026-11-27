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
        // 退弹固定耗时，单位为秒。
        private const float SecondsPerRound = 0.8f;
        // 记录已有散弹堆提交前后的发数，失败时用 Before 恢复。
        private readonly record struct StackChange(TLAmmoStackComponent Stack, int Before, int After);
        // 每条计划对应普通物品栏中一个已预留的空格。
        private readonly record struct NewStack(ItemPrefab Prefab, int Slot, int Count);
        /// <summary>保存本次要退出的弹序，每个计时周期只退出当前匣顶一发。</summary>
        private sealed record UnloadJob(Character Player, TLMagazineComponent Magazine, Identifier[] Rounds)
        {
            // Rounds 按匣底到匣顶排列，从数组末尾开始退出。
            internal int NextRoundIndex = Rounds.Length - 1;
            internal float TimeLeft = SecondsPerRound;
        }
        private static readonly List<UnloadJob> Jobs = new();

        /// <summary>权威端检查弹匣是否有尚未结束的逐发退弹任务。</summary>
        internal static bool IsUnloading(TLMagazineComponent magazine) => Jobs.Exists(job => job.Magazine == magazine);

        /// <summary>同一角色压弹和退弹互斥，也不能同时操作两个弹匣。</summary>
        internal static bool IsUnloading(Character player) => Jobs.Exists(job => job.Player == player);

        /// <summary>把退弹进度交给同一套手部动作，空手由弹匣所在槽位决定。</summary>
        internal static TLMagazineLoadingPose? GetLoadingPose(TLMagazineComponent magazine)
        {
            foreach (UnloadJob job in Jobs)
            {
                if (job.Magazine != magazine || job.Player.Inventory is not { } inventory) { continue; }

                bool holdsWithRightHand = inventory.GetItemInLimbSlot(InvSlotType.RightHand) == magazine.Item;
                return new TLMagazineLoadingPose(
                    job.Player.ID,
                    holdsWithRightHand,
                    job.NextRoundIndex < job.Rounds.Length - 1,
                    SecondsPerRound,
                    Math.Clamp(job.TimeLeft, 0f, SecondsPerRound));
            }
            return null;
        }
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
                TryBeginUnload(player, request) is { } reason)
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
                if (Entity.FindEntityByID(request.MagazineId) is not Item item ||
                    item.GetComponent<TLMagazineComponent>() is not { IsAmmoBusy: false } magazine)
                {
                    return;
                }
                TLMagazineHandling.MarkRequested(magazine);
                Plugin.Network.Send(TLNetworkHeader.MagazineUnloadRequest, request);
            }
            else if (GameMain.NetworkMember is null && TryBeginUnload(player, request) is { } reason)
            {
                ShowRejection(reason);
            }
        }
        /// <summary>在原版 HUD 上显示本次退弹被拒绝的原因。</summary>
        private static void ShowRejection(string reason)
        {
            TLMagazineHandling.ClearPending();
            GUI.AddMessage(reason, Color.OrangeRed, playSound: false);
        }
#endif
        /// <summary>检查互斥状态及整次操作所需空间，然后启动计时。</summary>
        private static string? TryBeginUnload(Character player, TLMagazineUnloadRequest request)
        {
            if (Entity.FindEntityByID(request.MagazineId) is not Item item ||
                item.GetComponent<TLMagazineComponent>() is not { } magazine)
            {
                return "请把弹匣拿在手里再退弹。";
            }
            if (TLMagazineHandLoading.IsLoading(player) ||
                TLMagazineHandLoading.GetLoadingPose(magazine).HasValue ||
                IsUnloading(player) || IsUnloading(magazine))
            {
                return "正在压弹或退弹，请先结束当前操作。";
            }

            // 退全部仍先检查整批容量。计时期间，提交每一发时还会重新检查空间。
            string? reason = TryUnload(player, request, commit: false);
            if (reason is not null) { return reason; }

            Jobs.Add(new UnloadJob(player, magazine, magazine.CopyRoundsToUnload(request.UnloadAll)));
            magazine.SyncAmmoState();
            return null;
        }

        /// <summary>按固定间隔逐发退弹，中途失去持握或交互能力时停止。</summary>
        internal static void Update(float deltaTime)
        {
            if (Jobs.Count == 0) { return; }
            if (GameMain.NetworkMember is { IsClient: true } ||
                GameMain.GameSession is not { IsRunning: true, RoundEnding: false } ||
                Entity.Spawner is not { Removed: false })
            {
                Clear();
                return;
            }

            for (int i = Jobs.Count - 1; i >= 0; i--)
            {
                UnloadJob job = Jobs[i];
                Item item = job.Magazine.Item;
                if (!TLMagazineHandLoading.CanUseHands(job.Player) || item.Removed || item.IsInRemoveQueue ||
                    item.ParentInventory != job.Player.Inventory || !job.Player.HeldItems.Contains(item) ||
                    !item.CanBeUnheld || !job.Player.CanInteractWith(item))
                {
                    RemoveJobAt(i);
                    continue;
                }

                job.TimeLeft -= deltaTime;
                if (job.TimeLeft > 0f) { continue; }

                // 只提交当前这一发，失败时保留此前已退出的弹药，并停止后续退弹。
                var request = new TLMagazineUnloadRequest(item.ID, job.Rounds[job.NextRoundIndex], false);
                string? reason = TryUnload(job.Player, request, commit: true);
                if (reason is not null)
                {
                    RemoveJobAt(i);
                    NotifyRejection(job.Player, reason);
                    continue;
                }

                // 成功退出一发后，复用压弹音效。已退出的弹药已放入普通物品栏。
                TLMagazineLoadingSound.NotifyRoundTransferred(job.Magazine, job.Player, isLoading: false);
                job.NextRoundIndex--;
                if (job.NextRoundIndex < 0)
                {
                    RemoveJobAt(i);
                    continue;
                }
                job.TimeLeft = SecondsPerRound;
                // 同步下一发开始时的进度和已更新的弹药余量。
                job.Magazine.SyncAmmoState();
            }
        }

        /// <summary>取消该角色指定弹匣的任务，尚未完成计时的一发留在弹匣中。</summary>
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

        /// <summary>先移除任务，再同步忙碌状态，让按钮在任务结束后恢复。</summary>
        private static void RemoveJobAt(int index)
        {
            TLMagazineComponent magazine = Jobs[index].Magazine;
            Jobs.RemoveAt(index);
            if (!magazine.Item.Removed && !magazine.Item.IsInRemoveQueue) { magazine.SyncAmmoState(); }
        }

        /// <summary>回合结束和插件卸载时释放任务引用。</summary>
        internal static void Clear() => Jobs.Clear();

        /// <summary>计时过程中空间不足或弹序改变时，向实际操作玩家提示一次。</summary>
        private static void NotifyRejection(Character player, string reason)
        {
#if SERVER
            Client? client = GameMain.Server?.ConnectedClients.FirstOrDefault(candidate => candidate.Character == player);
            if (client is { InGame: true, NeedsMidRoundSync: false })
            {
                Plugin.Network.SendToClient(client, TLNetworkHeader.MagazineUnloadRejected,
                    new TLMagazineUnloadRejected(reason));
            }
#elif CLIENT
            if (GameMain.NetworkMember is null && player == Character.Controlled) { ShowRejection(reason); }
#endif
        }

        /// <summary>规划退弹，commit 为 true 时提交。成功返回 null，拒绝时返回原因。</summary>
        private static string? TryUnload(Character player, TLMagazineUnloadRequest request, bool commit)
        {
            if (GameMain.NetworkMember is { IsClient: true } ||
                GameMain.GameSession is not { IsRunning: true, RoundEnding: false } ||
                Entity.Spawner is not { Removed: false } spawner ||
                !TLMagazineHandLoading.CanUseHands(player) ||
                player.Inventory is not { } inventory ||
                Entity.FindEntityByID(request.MagazineId) is not Item item ||
                item.Removed || item.IsInRemoveQueue || item.ParentInventory != inventory ||
                !player.HeldItems.Contains(item) || !item.CanBeUnheld || !player.CanInteractWith(item) ||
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
            // 启动任务时只做容量检查。每发计时完成后才提交实际转移。
            if (!commit) { return null; }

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
