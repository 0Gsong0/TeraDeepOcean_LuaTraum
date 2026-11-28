using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using System.Xml.Linq;

namespace TeraDeepOcean;

/// <summary>为原版发射路径准备混装弹匣的匣顶弹丸，发射后再更新实际弹序。</summary>
internal static class TLNativeMagazineFeed
{
    // 原版生成事件同步实例标签，客户端可区分真正的待发弹和普通弹丸。
    private static readonly Identifier ReadyRoundTag = "tl_native_feed_round".ToIdentifier();
    private static readonly HashSet<TLMagazineComponent> Pending = [];

    // 原版 Shoot 会先把弹丸从库位中取出。此时保留射出的弹丸，交给原版处理命中与清理。
    private static Item? firingRound;

    private readonly record struct FeedShot(
        TLMagazineComponent Magazine, Inventory Feed, Identifier AmmoType, Item? PreviousFiringRound);

    private static bool IsAuthority => GameMain.NetworkMember is not { IsClient: true };

    /// <summary>监听原版库存变动和发射，并在生成队列处理后刷新待发弹。</summary>
    internal static void Init(Harmony harmony)
    {
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(ItemContainer), nameof(ItemContainer.OnItemContained), [typeof(Item), typeof(bool)]),
            postfix: new HarmonyMethod(typeof(TLNativeMagazineFeed), nameof(AfterItemContained)));
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(ItemContainer), nameof(ItemContainer.OnItemRemoved), [typeof(Item)]),
            postfix: new HarmonyMethod(typeof(TLNativeMagazineFeed), nameof(AfterItemRemoved)));
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(ItemContainer), nameof(ItemContainer.Save), [typeof(XElement)]),
            postfix: new HarmonyMethod(typeof(TLNativeMagazineFeed), nameof(AfterContainerSaved)));
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(EntitySpawner), nameof(EntitySpawner.Update), [typeof(bool)]),
            postfix: new HarmonyMethod(typeof(TLNativeMagazineFeed), nameof(FlushPending)));
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(RangedWeapon), nameof(RangedWeapon.Use), [typeof(float), typeof(Character)]),
            prefix: new HarmonyMethod(typeof(TLNativeMagazineFeed), nameof(BeforeWeaponUse)));
        harmony.Patch(
            AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Shoot),
                [typeof(Character), typeof(Vector2), typeof(Vector2), typeof(float), typeof(List<Body>),
                    typeof(bool), typeof(float), typeof(float)]),
            prefix: new HarmonyMethod(typeof(TLNativeMagazineFeed), nameof(BeforeProjectileShoot)),
            finalizer: new HarmonyMethod(typeof(TLNativeMagazineFeed), nameof(AfterProjectileShoot)));
    }

    /// <summary>回收插件退出时尚未处理的供弹请求。</summary>
    internal static void Clear()
    {
        Pending.Clear();
        firingRound = null;
    }

    /// <summary>匣顶写入完成或弹匣移动后，将同一弹匣的刷新合并到下一次生成队列更新。</summary>
    internal static void QueueRefresh(TLMagazineComponent magazine)
    {
        if (IsAuthority && magazine.NativeFeedInventory is not null) { Pending.Add(magazine); }
    }

    /// <summary>原版放入弹匣后，根据武器的发射路径准备第一发。</summary>
    private static void AfterItemContained(ItemContainer __instance, Item __0) => QueueOnMagazineMove(__instance, __0);

    /// <summary>卸匣时重查供弹；临时弹丸被原版发射以外的操作移走时将它回收。</summary>
    private static void AfterItemRemoved(ItemContainer __instance, Item __0)
    {
        if (!IsAuthority) { return; }

        QueueOnMagazineMove(__instance, __0);
        if (__0 != firingRound && !__0.Removed && __0.HasTag(ReadyRoundTag) &&
            __instance.Item.GetComponent<TLMagazineComponent>() is { } magazine &&
            magazine.NativeFeedInventory == __instance.Inventory)
        {
            Entity.Spawner?.AddItemToRemoveQueue(__0);
            QueueRefresh(magazine);
        }
    }

    /// <summary>只跟踪装入或卸下原版发射路径枪械的混装弹匣。</summary>
    private static void QueueOnMagazineMove(ItemContainer container, Item item)
    {
        if (item.GetComponent<TLMagazineComponent>() is { } magazine &&
            container.Item.GetComponent<TLFirearmComponent>() is { FiringPath: TLFirearmFiringPath.Native })
        {
            QueueRefresh(magazine);
        }
    }

    /// <summary>供弹槽随存档保留，里面的临时实体从弹序重建。</summary>
    private static void AfterContainerSaved(ItemContainer __instance, XElement __result)
    {
        if (__instance.Item.GetComponent<TLMagazineComponent>() is { } magazine &&
            magazine.NativeFeedInventory == __instance.Inventory &&
            __instance.Inventory.GetItemAt(0) is { } round && round.HasTag(ReadyRoundTag))
        {
            __result.SetAttributeValue("contained", string.Empty);
        }
    }

    /// <summary>等原版先发布弹匣生成和旧弹移除事件，再把当前匣顶带入场景。</summary>
    private static void FlushPending(EntitySpawner __instance, bool __0)
    {
        if (Pending.Count == 0 || !IsAuthority || __instance != Entity.Spawner || __instance.Removed ||
            GameMain.GameSession is not { IsRunning: true, RoundEnding: false })
        {
            return;
        }
#if SERVER
        if (!__0) { return; }
#endif

        TLMagazineComponent[] work = Pending.ToArray();
        Pending.Clear();
        foreach (TLMagazineComponent magazine in work)
        {
            Refresh(magazine, __instance);
        }
    }

    /// <summary>使供弹槽与服务器当前匣顶一致。更换旧弹时先等待原版移除占位。</summary>
    private static void Refresh(TLMagazineComponent magazine, EntitySpawner spawner)
    {
        Item magazineItem = magazine.Item;
        if (magazineItem.Removed || magazineItem.IsInRemoveQueue || magazine.NativeFeedInventory is not { } feed)
        {
            return;
        }

        ItemPrefab? desired = magazineItem.ParentInventory?.Owner is Item { Removed: false, IsInRemoveQueue: false } gun &&
            gun.GetComponent<TLFirearmComponent>() is { FiringPath: TLFirearmFiringPath.Native } firearm &&
            firearm.GetMagazine() == magazineItem && !magazine.TopAmmoType.IsEmpty
                ? TLAmmoStackComponent.FindProjectilePrefab(magazine.TopAmmoType)
                : null;

        if (feed.GetItemAt(0) is { } existing)
        {
            if (!existing.HasTag(ReadyRoundTag) ||
                (existing.Prefab == desired && GetReadyProjectile(feed) is not null))
            {
                return;
            }

            spawner.AddItemToRemoveQueue(existing);
            if (desired is not null) { QueueRefresh(magazine); }
            return;
        }

        if (desired is null || !feed.CanBePutInSlot(desired, 0, condition: null)) { return; }

        // 在位置和实例标签都确定后发布生成事件。随后发出原版槽位状态，校正客户端仍保留旧待发弹的情况。
        var round = new Item(desired, magazineItem.Position, magazineItem.Submarine)
        {
            ShouldBeSaved = false
        };
        if (round.body is null || round.GetComponent<Projectile>() is null ||
            !feed.TryPutItem(round, 0, allowSwapping: false, allowCombine: false, user: null,
                createNetworkEvent: false, triggerOnInsertedEffects: false))
        {
            round.Remove();
            return;
        }

        round.AddTag(ReadyRoundTag);
#if SERVER
        spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(round));
        feed.CreateNetworkEvent();
#endif
    }

    /// <summary>读取仍在供弹槽、尚未被发射或移除的原版弹丸。</summary>
    private static Projectile? GetReadyProjectile(Inventory feed) =>
        feed.GetItemAt(0) is { Removed: false, IsInRemoveQueue: false, body: not null } round &&
        round.ParentInventory == feed && round.HasTag(ReadyRoundTag) &&
        round.GetComponent<Projectile>() is { IsActive: false, StickTarget: null } projectile
            ? projectile
            : null;

    /// <summary>混装供弹槽有真正可发射的弹丸时才进入原版开火流程。</summary>
    private static bool BeforeWeaponUse(RangedWeapon __instance, Character? __1, ref bool __result)
    {
        if (__1 is { } reloader && TLFirearmReload.IsBusy(reloader, __instance.Item))
        {
            __result = false;
            return false;
        }

        if (__instance.Item.GetComponent<TLFirearmComponent>() is not { FiringPath: TLFirearmFiringPath.Native } firearm ||
            firearm.GetMagazine()?.GetComponent<TLMagazineComponent>() is not { } magazine)
        {
            return true;
        }

#if CLIENT
        // 待发槽可能正等待补弹或同步。只在实际弹序为空，或已收到空匣快照时提示。
        if (__1 is { } shooter && shooter == Character.Controlled &&
            (IsAuthority ? magazine.TopAmmoType.IsEmpty : magazine.IsKnownEmpty))
        {
            GUI.AddMessage(TextManager.Get("ItemMsgAmmoRequired"), Color.Red);
            __result = false;
            return false;
        }
#endif

        if (__instance.ReloadTimer > 0f ||
            (magazine.NativeFeedInventory is { } feed && GetReadyProjectile(feed) is { } ready &&
             (!IsAuthority || ready.Item.Prefab == TLAmmoStackComponent.FindProjectilePrefab(magazine.TopAmmoType)) &&
             __instance.FindProjectile() == ready))
        {
            return true;
        }

        // 空匣或换弹中的供弹槽由后台刷新，原版不会在这一帧推进冷却或播放枪口效果。
        __result = false;
        return false;
    }

    /// <summary>发射前记录待发弹所在的弹匣，原版取走该弹时不执行临时弹丸回收。</summary>
    private static bool BeforeProjectileShoot(Projectile __instance, out FeedShot? __state)
    {
        __state = null;
        Item round = __instance.Item;
        if (!IsAuthority || !round.HasTag(ReadyRoundTag)) { return true; }
        if (round.IsInRemoveQueue) { return false; }

        // 已发射的实体可能继续存在。只有仍在混装供弹槽里的实体需要扣弹事务。
        if (round.ParentInventory is not { Owner: Item magazineItem } feed ||
            magazineItem.GetComponent<TLMagazineComponent>() is not { } magazine || magazine.NativeFeedInventory != feed)
        {
            return true;
        }

        if (__instance.Launcher?.GetComponent<TLFirearmComponent>() is not { FiringPath: TLFirearmFiringPath.Native } firearm ||
            firearm.GetMagazine() != magazineItem ||
            GetReadyProjectile(feed) != __instance ||
            round.Prefab != TLAmmoStackComponent.FindProjectilePrefab(magazine.TopAmmoType))
        {
            return false;
        }

        __state = new FeedShot(magazine, feed, magazine.TopAmmoType, firingRound);
        firingRound = round;
        return true;
    }

    /// <summary>只有原版已把记录的待发弹取出，才从权威混装清单扣一发并补弹。</summary>
    private static void AfterProjectileShoot(Projectile __instance, FeedShot? __state)
    {
        if (__state is not { } shot) { return; }
        firingRound = shot.PreviousFiringRound;
        if (__instance.Item.ParentInventory == shot.Feed) { return; }

        // 射出后让实际弹丸继续遵循原版命中、弹道和移除规则。
        __instance.Item.ShouldBeSaved = true;
        if (shot.Magazine.TopAmmoType != shot.AmmoType || !shot.Magazine.TryPopRound(out _))
        {
            // 原版发射期间弹匣已变化时，按当前弹序重新准备待发弹。
            QueueRefresh(shot.Magazine);
        }
    }
}
