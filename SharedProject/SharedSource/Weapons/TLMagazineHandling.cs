using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using HarmonyLib;
using System;
#if CLIENT
using Microsoft.Xna.Framework.Input;
#endif

namespace TeraDeepOcean;

/// <summary>取消发包者本人在指定弹匣上的压弹或退弹任务。</summary>
[NetworkSerialize]
internal readonly record struct TLMagazineCancelRequest(ushort MagazineId) : INetSerializableStruct;

/// <summary>处理弹匣操作的取消输入，以及等待服务器确认期间的按钮状态。</summary>
internal static class TLMagazineHandling
{
    /// <summary>服务器注册取消请求，客户端在原版处理 Esc 之前读取该按键。</summary>
    internal static void Init(Harmony harmony)
    {
#if SERVER
        Plugin.Network.RegisterHandler<TLNetworkHeader, TLMagazineCancelRequest>(
            TLNetworkHeader.MagazineCancelRequest, OnCancelRequest);
#elif CLIENT
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(PlayerInput), nameof(PlayerInput.Update), [typeof(double)]),
            postfix: new HarmonyMethod(typeof(TLMagazineHandling), nameof(AfterInputUpdate)));
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(GUI), nameof(GUI.TogglePauseMenu), Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(TLMagazineHandling), nameof(BeforeTogglePauseMenu)));
#endif
    }

    /// <summary>仅取消该角色自己的任务，然后同步当前弹匣状态作为确认。</summary>
    private static void Cancel(Character player, ushort magazineId)
    {
        TLMagazineHandLoading.Cancel(player, magazineId);
        TLMagazineUnloading.Cancel(player, magazineId);
        if (Entity.FindEntityByID(magazineId) is Item { Removed: false, IsInRemoveQueue: false } item &&
            item.ParentInventory == player.Inventory)
        {
            item.GetComponent<TLMagazineComponent>()?.SyncAmmoState();
        }
    }

#if SERVER
    /// <summary>从连接取得实际角色，客户端提供的 ID 只能用于选择待取消的弹匣。</summary>
    private static void OnCancelRequest(TLMagazineCancelRequest request, Client sender)
    {
        if (sender is { InGame: true, NeedsMidRoundSync: false, Character: { } player })
        {
            Cancel(player, request.MagazineId);
        }
    }
#elif CLIENT
    // 记录刚刚提交的操作，让服务器回包之前按钮也能及时禁用。
    private static TLMagazineComponent? pendingMagazine;
    private static Character? pendingPlayer;
    private static double pendingUntil;
    // 当前输入更新的 Esc 已用于取消操作时，跳过随后发生的暂停菜单切换。
    private static bool consumedEscape;
    // 放在 TLMagazineHandling 的客户端区块中。
    internal static event Action<Character, Item>? LoadingCanceledByEscape;

    /// <summary>联机请求提交后暂时标记忙碌，收到弹匣状态或拒绝消息后清除。</summary>
    internal static void MarkRequested(TLMagazineComponent magazine)
    {
        pendingMagazine = magazine;
        pendingPlayer = Character.Controlled;
        pendingUntil = Timing.TotalTime + 2.0;
    }

    /// <summary>检查指定弹匣是否还在等待当前角色操作的确认。</summary>
    internal static bool IsPending(TLMagazineComponent magazine) => pendingMagazine == magazine &&
        !magazine.Item.Removed && !magazine.Item.IsInRemoveQueue &&
        pendingPlayer == Character.Controlled && Timing.TotalTime < pendingUntil;

    /// <summary>弹匣状态事件返回后，以服务器的忙碌状态替代临时标记。</summary>
    internal static void OnStateReceived(TLMagazineComponent magazine)
    {
        if (pendingMagazine == magazine) { ClearPending(); }
    }

    /// <summary>操作被服务器拒绝时解除临时按钮锁定。</summary>
    internal static void ClearPending()
    {
        pendingMagazine = null;
        pendingPlayer = null;
        pendingUntil = 0;
    }

    /// <summary>输入状态刚刷新时处理 Esc，单机立即取消，联机交给服务器取消。</summary>
    private static void AfterInputUpdate()
    {
        consumedEscape = false;
        if (Screen.Selected != GameMain.GameScreen ||
            GameMain.GameSession is not { IsRunning: true, RoundEnding: false })
        {
            ClearPending();
            return;
        }
        if (GUI.PauseMenuOpen || !PlayerInput.KeyHit(Keys.Escape) ||
            Character.Controlled is not { } player)
        {
            return;
        }

        // 刚拖出的弹匣可能尚未同步到手中，先检查等待中的请求。
        TLMagazineComponent? magazine = pendingMagazine;
        if (magazine is null || !IsPending(magazine))
        {
            magazine = player.HeldItems.Select(item => item.GetComponent<TLMagazineComponent>())
                .FirstOrDefault(component => component is { IsAmmoBusy: true });
        }
        if (magazine is null) { return; }

        consumedEscape = true;
        if (GameMain.Client is { connected: true })
        {
            MarkRequested(magazine);
            Plugin.Network.Send(TLNetworkHeader.MagazineCancelRequest,
                new TLMagazineCancelRequest(magazine.Item.ID));
        }
        else if (GameMain.NetworkMember is null)
        {
            // 读取指定弹匣的压弹任务。这个查询只检查压弹。
            bool wasLoading = TLMagazineHandLoading.GetLoadingPose(magazine) is { } pose &&
                              pose.LoaderId == player.ID;
            Cancel(player, magazine.Item.ID);
            // 确认这次 Esc 实际结束了压弹任务，再通知教程。
            if (wasLoading && TLMagazineHandLoading.GetLoadingPose(magazine) is null)
            {
                LoadingCanceledByEscape?.Invoke(player, magazine.Item);
            }
        }
    }

    /// <summary>同一次 Esc 用于取消压弹或退弹后，让游戏继续运行。</summary>
    private static bool BeforeTogglePauseMenu() => !consumedEscape;
#endif

    /// <summary>插件卸载时清理输入及临时请求状态。</summary>
    internal static void Clear()
    {
#if CLIENT
        ClearPending();
        consumedEscape = false;
#endif
    }
}

public sealed partial class TLMagazineComponent
{
#if CLIENT
    // 服务器确认的逐发退弹状态，与压弹姿势快照一同同步。
    private bool syncedIsUnloading;
#endif

    /// <summary>压弹、退弹或等待操作确认期间，退弹按钮保持禁用。</summary>
    internal bool IsAmmoBusy
    {
        get
        {
#if CLIENT
            if (GameMain.NetworkMember is { IsClient: true })
            {
                return syncedLoadingPose.HasValue || syncedIsUnloading || TLMagazineHandling.IsPending(this);
            }
#endif
            return TLMagazineHandLoading.GetLoadingPose(this).HasValue || TLMagazineUnloading.IsUnloading(this);
        }
    }
}
