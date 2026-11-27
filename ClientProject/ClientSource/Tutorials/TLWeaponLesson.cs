using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TeraDeepOcean
{
    internal sealed class TLWeaponLesson
    {
        private readonly Character player;
        private readonly Item cabinet;
        private readonly Item ammo;
        private readonly Item magazine;
        private bool explained;
        private bool suppliesTaken;

        private bool practicingLoading;
        private bool showingCancelHint;
        private int roundsBeforeLoading;
        // 每发成功压入后，FreeSpace 才会减少。
        private TLMagazineComponent MagazineComponent => magazine.GetComponent<TLMagazineComponent>()!;
        private int MagazineRoundCount => MagazineComponent.Capacity - MagazineComponent.FreeSpace;

        // null 表示没有待弹出的面板。有值时表示还要等待多少秒。
        private float? cancelSuccessPanelTimeLeft;
        // 缓存训练散弹堆的组件，以便弹堆耗尽后仍能读到 0 发。
        private readonly TLAmmoStackComponent trainingAmmo;
        internal TLWeaponLesson(Character player)
        {
            this.player = player;

            cabinet = Item.ItemList.FirstOrDefault(item =>
                item.Submarine == Submarine.MainSub &&
                item.HasTag("tl_tutorial_weapon_cabinet".ToIdentifier()))
                ?? throw new InvalidOperationException("训练潜艇缺少武器训练柜。");

            ammo = cabinet.OwnInventory?.AllItems.FirstOrDefault(item =>
                item.GetComponent<TLAmmoStackComponent>() is not null)
                ?? throw new InvalidOperationException("请在训练柜中放入一堆模组散弹。");
            // 放在构造函数找到 ammo 之后。上面的查找已确认它有该组件。
            trainingAmmo = ammo.GetComponent<TLAmmoStackComponent>()!;
            magazine = cabinet.OwnInventory?.AllItems.FirstOrDefault(item =>
                item.GetComponent<TLMagazineComponent>() is not null)
                ?? throw new InvalidOperationException("请在训练柜中放入一个模组弹匣。");
        }
        internal void Begin()
        {
            TLTutorialHud.SetHeader("武器系统教程", "本教程将教学您关于 散弹子弹/混装弹夹/武器系统 等相关内容");

            // 从柜子的绘制坐标换算屏幕位置，箭头会跟随摄像机移动。
            TLTutorialHud.SetArrow(
                camera => cabinet.Removed
                    ? null
                    : camera.WorldToScreen(cabinet.DrawPosition) - new Vector2(0f, 22f * GUI.Scale),
                "请打开柜子取出子弹和弹夹");
        }
        internal void Update(float deltaTime)
        {
            if (UpdateCancelSuccessPanel(deltaTime)) { return; }
            if (suppliesTaken)
            {
                UpdateLoadingPractice();
                return;
            }
            if (player.Inventory is not { } inventory) { return; }
            // 领取弹药
            if (!explained && ammo.ParentInventory == inventory)
            {
                explained = true;
                TLTutorialHud.ShowPanel(_ => GetAmmoSlotCenter(), "散弹堆",
                    "这个图标代表一堆同弹种的散弹。右下角的数字是剩余发数。"
                    + "拖动时可以使用Ctrl取一发或Shift取一半拆成小堆。"
                    + "您无需担心性能问题，此处的子弹采用数据存储，此处的x30实际上是一个item");
                return;
            }
            // 关闭面板后，箭头继续指向训练柜，直到两件物资都已取出。
            if (explained && ammo.ParentInventory == inventory && magazine.ParentInventory == inventory)
            {
                suppliesTaken = true;
                TLTutorialHud.ClearArrow();
                TLTutorialHud.ShowPanel(_ => GetMagazineSlotCenter(), "弹夹的装填",
                    "这是本模组的弹夹，它需要压弹来进行装填。"
                    + "支持混压不同类型但相同口径的子弹。"
                    + "现在试着把子弹压进来（把子弹拖拽到弹夹身上）", onContinue: BeginLoadingPractice);
            }
        }
        // 返回 true 表示当前帧由成功提示处理，暂时跳过其余武器教学步骤。
        private bool UpdateCancelSuccessPanel(float deltaTime)
        {
            // remaining 是这一帧开始时的剩余时间。
            if (cancelSuccessPanelTimeLeft is not float remaining) { return false; }
            remaining -= deltaTime;
            if (remaining > 0f)
            {
                cancelSuccessPanelTimeLeft = remaining;
                return true;
            }
            // 先清掉计时器，让说明框只弹出一次。
            cancelSuccessPanelTimeLeft = null;
            TLTutorialHud.ShowPanel(
                anchor: _ => GetMagazineSlotCenter(), // 此锚点使用物品栏坐标，忽略摄像机参数。
                title: "弹夹中的子弹",
                text: "按 Esc 停止后，已经压进去的子弹依然留在弹夹中。"
                +"装填速度受影响于装填技能，通过装填子弹可以提升此技能等级。"
                +"在战斗中装填可能会受到压力值影响，导致正在装填的子弹掉到地上。");
            return true;
        }
        private void BeginLoadingPractice()
        {
            practicingLoading = true;
            showingCancelHint = false;
            roundsBeforeLoading = MagazineRoundCount;
            TLMagazineHandling.LoadingCanceledByEscape += OnLoadingCanceledByEscape;
            TLTutorialHud.SetHeader(
                "弹夹的装填",
                "把整堆散弹拖到训练弹夹上。");
        }
        private void UpdateLoadingPractice()
        {
            if (!practicingLoading || magazine.Removed) { return; }
            int currentRounds = MagazineRoundCount;
            bool isLoading = TLMagazineHandLoading.GetLoadingPose(MagazineComponent) is { } pose && pose.LoaderId == player.ID;
            if (!isLoading)
            {
                // 先比较本次装填前后的发数，再更新下一次练习的基准。
                bool loadedAnyRounds = currentRounds > roundsBeforeLoading;
                roundsBeforeLoading = currentRounds;
                // 任务装满或被打断后，下次练习从当前发数重新计算。
                roundsBeforeLoading = currentRounds;
                if (showingCancelHint && trainingAmmo.RoundCount == 0)
                {
                    showingCancelHint = false;
                    TLTutorialHud.SetHeader(
                        "弹夹的装填",
                        "训练散弹已全部压入。请重新开始教程，练习在压弹途中按 Esc 停止。");
                }
                if (showingCancelHint || loadedAnyRounds)
                {
                    showingCancelHint = false;
                    TLTutorialHud.SetHeader(
                        "弹夹的装填",
                        MagazineComponent.FreeSpace == 0
                            ? "弹夹已满。先退出几发，再把剩余散弹拖到弹夹上。"
                            : "压弹已停止。把剩余散弹拖到弹夹上，再练习按 Esc 停止。");
                }
                return;
            }
            if (!showingCancelHint && currentRounds > roundsBeforeLoading)
            {
                showingCancelHint = true;
                TLTutorialHud.SetHeader(
                    "停止压弹",
                    "已经压入至少一发。现在按 Esc 停止压弹。");
            }
        }
        private void OnLoadingCanceledByEscape(Character actor, Item canceledMagazine)
        {
            // 只认这名玩家、这个训练弹匣，以及已经压入过一发的操作。
            if (!practicingLoading || actor != player || canceledMagazine != magazine ||
                MagazineRoundCount <= roundsBeforeLoading)
            {
                return;
            }
            End();
            TLTutorialHud.SetHeader(
                "停止压弹成功",
                "已压入的子弹仍留在弹夹中。");
            cancelSuccessPanelTimeLeft = 3f;
            if (TLTutorialSession.Assistant is { } assistant)
            {
                assistant.Speak("是个人物...");
            }
        }
        internal void End()
        {
            practicingLoading = false;
            cancelSuccessPanelTimeLeft = null;
            TLMagazineHandling.LoadingCanceledByEscape -= OnLoadingCanceledByEscape;
        }
        private Vector2? GetAmmoSlotCenter()
        {
            if (player.Inventory is not { } inventory ||
                inventory.visualSlots is not { } slots)
            {
                return null;
            }

            int index = inventory.FindIndex(ammo);
            if (index < 0 || index >= slots.Length) { return null; }

            var slot = slots[index];
            return new Vector2(slot.Rect.Center.X, slot.Rect.Center.Y) + slot.DrawOffset;
        }
        private Vector2? GetMagazineSlotCenter()
        {
            if (player.Inventory is not { } inventory ||
                inventory.visualSlots is not { } slots)
            {
                return null;
            }

            int index = inventory.FindIndex(magazine);
            if (index < 0 || index >= slots.Length) { return null; }

            var slot = slots[index];
            return new Vector2(slot.Rect.Center.X, slot.Rect.Center.Y) + slot.DrawOffset;
        }
    }
}
