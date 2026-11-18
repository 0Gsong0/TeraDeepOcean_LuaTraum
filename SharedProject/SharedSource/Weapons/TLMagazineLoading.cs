using System;
using System.Collections.Generic;
using System.Text;

namespace TeraDeepOcean
{
    internal static class TLMagazineLoading
    {
        /// <summary>按剩余空间装填，并从来源堆扣除实际装入的发数。</summary>
        /// <param name="sourceStack">已通过访问和数量校验的来源散弹堆。</param>
        /// <param name="magazine">已通过访问校验的目标弹匣。</param>
        /// <param name="requestedCount">本次拖动选中的发数。</param>
        /// <param name="spawner">来源堆耗尽时，用于排队回收其物品实体。</param>
        internal static bool TryLoad(TLAmmoStackComponent sourceStack,TLMagazineComponent magazine,int requestedCount,EntitySpawner spawner)
        {
            // 当前弹匣只记录弹种，散弹堆的物品状态不参与装填判定。
            Item sourceItem = sourceStack.Item;
            // originalCount 用于计算余量，也用于失败时恢复来源。
            int originalCount = sourceStack.RoundCount;
            Identifier ammoType = sourceStack.AmmoType;
            if (requestedCount <= 0 ||
                requestedCount > originalCount ||
                !magazine.Accepts(ammoType))
            {
                return false;
            }
            // 装不下的发数留在来源堆。
            int roundsToLoad = Math.Min(requestedCount, magazine.FreeSpace);
            if (roundsToLoad <= 0)
            {
                return false;
            }
            // 两次写入在同一次游戏更新中完成。两边都成功后才同步。
            int remainingCount = originalCount - roundsToLoad;
            if (!sourceStack.TrySetRoundCount(remainingCount, synchronize: false))
            {
                return false;
            }
            // TryPushRounds 返回 false 时，弹匣尚未写入任何一发。
            if (!magazine.TryPushRounds(ammoType, roundsToLoad, synchronize: false))
            {
                sourceStack.TrySetRoundCount(originalCount, synchronize: false);
                return false;
            }
            magazine.SyncAmmoState();
            if (remainingCount == 0)
            {
                spawner.AddItemToRemoveQueue(sourceItem);
            }
#if SERVER
            else
            {
                sourceStack.QueueRoundCountSync();
            }
#endif
            return true;
        }
    }
}
