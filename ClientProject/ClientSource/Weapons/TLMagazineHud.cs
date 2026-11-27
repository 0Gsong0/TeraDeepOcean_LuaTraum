using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TeraDeepOcean
{
    public sealed partial class TLMagazineComponent
    {
        // 按钮随组件复用。空匣、压弹、退弹和等待确认时禁用。
        private GUIButton? unloadOneButton;
        private GUIButton? unloadAllButton;
        /// <summary>双手都有弹匣时，优先显示右手弹匣的按钮。</summary>
        private static Item? GetHudMagazine(Character player)
        {
            Item? right = player.Inventory?.GetItemInLimbSlot(InvSlotType.RightHand);
            return right?.GetComponent<TLMagazineComponent>() is not null
                ? right
                : player.Inventory?.GetItemInLimbSlot(InvSlotType.LeftHand);
        }
        /// <summary>由原版装备 HUD 调用。收起弹匣后停止把按钮加入界面。</summary>
        public override void AddToGUIUpdateList(int order = 0)
        {
            if (Screen.Selected != GameMain.GameScreen ||
                Character.Controlled is not { } player || GetHudMagazine(player) != Item)
            {
                return;
            }

            if (GuiFrame is null) { CreateUnloadHud(); }

            bool canUnload = !TopAmmoType.IsEmpty && !IsAmmoBusy;
            unloadOneButton!.Enabled = canUnload;
            unloadAllButton!.Enabled = canUnload;
            base.AddToGUIUpdateList(order);
        }
        /// <summary>第一次手持时，在屏幕左下方创建一行测试按钮。</summary>
        private void CreateUnloadHud()
        {
            GuiFrame = new GUIFrame(
                new RectTransform(new Point(250, 36), GUI.Canvas, Anchor.BottomLeft)
                {
                    ScreenSpaceOffset = new Point(24, -150)
                },
                style: null)
            {
                CanBeFocused = false
            };
            unloadOneButton = new GUIButton(new RectTransform(new Vector2(0.48f, 1f), GuiFrame.RectTransform, Anchor.CenterLeft),"退一发");
            unloadAllButton = new GUIButton(new RectTransform(new Vector2(0.48f, 1f), GuiFrame.RectTransform, Anchor.CenterRight),"退出全部");
            unloadOneButton.OnClicked = (_, _) => RequestUnload(all: false);
            unloadAllButton.OnClicked = (_, _) => RequestUnload(all: true);
        }
        /// <summary>点击时再次确认弹匣仍在手中，并提交当前可见的匣顶弹种。</summary>
        private bool RequestUnload(bool all)
        {
            Identifier visibleTop = TopAmmoType;
            if (Character.Controlled is { } player && GetHudMagazine(player) == Item &&
                !visibleTop.IsEmpty && !IsAmmoBusy)
            {
                TLMagazineUnloading.Request(player, new TLMagazineUnloadRequest(Item.ID, visibleTop, all));
            }

            return true;
        }
    }
}
