using Barotrauma.Networking;
using System;
using System.Collections.Generic;
using System.Text;

namespace TeraDeepOcean
{
    /// <summary>服务器在每发成功压入或退出后发送的表现通知。</summary>
    /// <param name="MagazineId">发出声音的弹匣实体 ID。</param>
    /// <param name="PlayerId">操作角色的实体 ID，供原版音效选择接口使用。</param>
    /// <param name="IsLoading">是否压入了一发，只有压弹会显示 +1。</param>
    [NetworkSerialize]
    internal readonly record struct TLMagazineRoundTransferredMessage(
        ushort MagazineId,
        ushort PlayerId,
        bool IsLoading) : INetSerializableStruct;
    internal static class TLMagazineLoadingSound
    {
        /// <summary>插件初始化时注册客户端接收入口。</summary>
        internal static void RegisterHandlers()
        {
#if CLIENT
            Plugin.Network.RegisterHandler<TLNetworkHeader, TLMagazineRoundTransferredMessage>(
                TLNetworkHeader.MagazineRoundTransferred, OnRoundTransferred);
#endif
        }
        /// <summary>由权威端在一发弹药成功转移后通知客户端播放表现。</summary>
        internal static void NotifyRoundTransferred(TLMagazineComponent magazine, Character player, bool isLoading)
        {
#if SERVER
            // server 提供当前已经连接的玩家列表。
            if (GameMain.Server is not { } server)
            {
                return;
            }

            // 具体声音由接收端按弹匣 XML 的配置选择。
            var message = new TLMagazineRoundTransferredMessage(magazine.Item.ID, player.ID, isLoading);

            // client 是本次通知的接收者。跳过尚未进入游戏或正在中途同步的连接。
            foreach (Client client in server.ConnectedClients)
            {
                if (!client.InGame || client.NeedsMidRoundSync)
                {
                    continue;
                }

                Plugin.Network.SendToClient(
                    client,
                    TLNetworkHeader.MagazineRoundTransferred,
                    message);
            }
#elif CLIENT
            // 单机直接播放当前弹匣组件的声音。
            if (GameMain.NetworkMember is null)
            {
                PlayRoundTransferEffects(magazine, player, isLoading);
            }
#endif
        }
#if CLIENT
        /// <summary>收到服务器的单发转移通知后，播放对应弹匣的表现。</summary>
        private static void OnRoundTransferred(TLMagazineRoundTransferredMessage message)
        {
            // item 和 magazine 必须仍然存在。中途同步期间跳过声音。
            if (GameMain.Client is not { connected: true, MidRoundSyncing: false } ||
                GameMain.GameSession is not { IsRunning: true, RoundEnding: false } ||
                Entity.FindEntityByID(message.MagazineId) is not Item item ||
                item.Removed ||
                item.IsInRemoveQueue ||
                item.GetComponent<TLMagazineComponent>() is not { } magazine)
            {
                return;
            }

            // 操作者可能已经离开客户端的实体列表。
            // 原版 PlaySound 接受 null，Random 模式仍可正常选择声音。
            Character? player = Entity.FindEntityByID(message.PlayerId) as Character;
            PlayRoundTransferEffects(magazine, player, message.IsLoading);
        }

        /// <summary>复用弹匣的随机音效，压入时额外显示本地 +1 浮字。</summary>
        private static void PlayRoundTransferEffects(TLMagazineComponent magazine, Character? player, bool isLoading)
        {
            magazine.PlaySound(ActionType.OnUse, player);
            if (isLoading) { ShowRoundLoadedPopup(magazine, player); }
        }
        /// <summary>在本地玩家成功压弹的位置显示一次上浮的 +1。</summary>
        /// <param name="magazine">刚刚成功压入一发的弹匣。</param>
        /// <param name="loader">执行压弹的角色。</param>
        private static void ShowRoundLoadedPopup(TLMagazineComponent magazine,Character? loader)
        {
            // 只向实际执行压弹的本地玩家显示。
            if (loader is null || loader != Character.Controlled)
            {
                return;
            }
            // item 是本次浮字对应的弹匣实体。
            Item item = magazine.Item;
            if (item.Removed || item.IsInRemoveQueue)
            {
                return;
            }
            // position 使用弹匣所在潜艇的局部坐标。
            // 世界坐标的 Y 正方向向上，因此加 20 表示弹匣上方。
            Vector2 position = item.Position + new Vector2(0f, 20f);
            // velocity 是每秒的上浮速度，单位为游戏像素。
            Vector2 velocity = new Vector2(0f, 24f);
            // submarineId 让原版浮字跟随潜艇移动。
            // 弹匣在潜艇外时，position 自身就是世界坐标。
            int submarineId = item.Submarine is { } submarine
                ? submarine.ID
                : -1;
            // 由原版管理浮字的绘制、移动、淡出和到期清理。
            GUI.AddMessage(
                "+1",
                Color.LightGreen,
                pos: position,
                velocity: velocity,
                lifeTime: 0.7f,
                playSound: false,
                subId: submarineId);
        }
#endif
    }
}
