using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TeraDeepOcean
{
    internal static class TLTutorialHud
    {
        private sealed record Arrow(Func<Camera, Vector2?> Target, string Caption);
        private sealed record Panel(Func<Camera, Vector2?> Anchor, string Title, string Text, Action? OnContinue);
        private static string heading = "";
        private static string instruction = "";
        private static Arrow? arrow;
        private static Panel? panel;
        private static bool readyForKey;
        internal static void Init(Harmony harmony)
        {
            harmony.Patch(
                AccessTools.DeclaredMethod(typeof(GUI), nameof(GUI.Draw),
                    new[] { typeof(Camera), typeof(SpriteBatch) }),
                postfix: new HarmonyMethod(typeof(TLTutorialHud), nameof(Draw)));

            harmony.Patch(
                AccessTools.PropertyGetter(typeof(GameMode), nameof(GameMode.Paused)),
                postfix: new HarmonyMethod(typeof(TLTutorialHud), nameof(ApplyPause)));

            harmony.Patch(
                AccessTools.DeclaredMethod(typeof(PlayerInput), nameof(PlayerInput.Update),
                    new[] { typeof(double) }),
                postfix: new HarmonyMethod(typeof(TLTutorialHud), nameof(ReadContinueKey)));
        }
        internal static void SetHeader(string title, string text)
        {
            heading = title;
            instruction = text;
        }
        // target 返回箭头尖端的屏幕坐标。返回 null 时隐藏箭头。
        internal static void SetArrow(Func<Camera, Vector2?> target, string caption) =>
            arrow = new Arrow(target, caption);
        internal static void ClearArrow() => arrow = null;
        // anchor 是说明面板要靠近的屏幕位置。关闭后可以执行可选回调。
        internal static void ShowPanel(Func<Camera, Vector2?> anchor, string title, string text, Action? onContinue = null)
        {
            panel = new Panel(anchor, title, text, onContinue);
            readyForKey = false;
        }
        internal static void Clear()
        {
            SetHeader("", "");
            ClearArrow();
            panel = null;
            readyForKey = false;
        }
        private static void ApplyPause(GameMode __instance, ref bool __result)
        {
            if (panel is not null && TLTutorialSession.IsActive &&
                GameMain.GameSession?.GameMode == __instance)
            {
                __result = true;
            }
        }
        private static void ReadContinueKey(ref bool ___allowInput)
        {
            if (panel is not { } current || !TLTutorialSession.IsActive ||!GameMain.WindowActive || !___allowInput)
            {
                return;
            }
            // 原版下次更新会重设 allowInput。这一帧由面板处理输入。
            ___allowInput = false;
            bool keyDown = PlayerInput.GetKeyboardState.GetPressedKeys().Length > 0;
            // 先等待原来按住的键松开，再接受一次新按键。
            if (!readyForKey)
            {
                readyForKey = !keyDown;
                return;
            }
            if (!keyDown) { return; }
            panel = null;
            current.OnContinue?.Invoke();
        }
        // __0 和 __1 分别是原版 GUI.Draw 的摄像机和 SpriteBatch。
        private static void Draw(Camera __0, SpriteBatch __1)
        {
            if (!TLTutorialSession.IsActive || GUI.PauseMenuOpen ||
                GUI.DisableHUD || __0 is null)
            {
                return;
            }
            float scale = GUI.Scale;
            float centerX = GameMain.GraphicsWidth * 0.5f;
            float titleY = GameMain.GraphicsHeight * 0.18f;
            DrawCentered(__1, GUIStyle.LargeFont, heading, centerX, titleY);
            DrawCentered(__1, GUIStyle.Font, instruction, centerX, titleY + GUIStyle.LargeFont.MeasureString(heading).Y + 8f * scale);
            if (panel is null && arrow is { } guide && guide.Target(__0) is Vector2 tip)
            {
                DrawArrow(__1, guide.Caption, tip, scale);
            }
            if (panel is { } current)
            {
                // 格子坐标暂时不可用时，把说明放到画面中部。
                Vector2 anchor = current.Anchor(__0) ??
                    new Vector2(centerX, GameMain.GraphicsHeight * 0.6f);
                DrawPanel(__1, current, anchor, scale);
            }
        }
        private static void DrawArrow(SpriteBatch batch, string caption, Vector2 tip, float scale)
        {
            Vector2 tail = tip - new Vector2(0f, 58f * scale);
            Vector2 left = tip + new Vector2(-16f, -19f) * scale;
            Vector2 right = tip + new Vector2(16f, -19f) * scale;
            float width = Math.Max(2f, 6f * scale);

            GUI.DrawLine(batch, tail, tip, Color.White, width: width);
            GUI.DrawLine(batch, left, tip, Color.White, width: width);
            GUI.DrawLine(batch, right, tip, Color.White, width: width);

            DrawCentered(batch, GUIStyle.Font, caption, tip.X, tip.Y + 8f * scale);
        }
        private static void DrawPanel(SpriteBatch batch, Panel current, Vector2 anchor, float scale)
        {
            const string continueText = "按任意键继续";
            GUIFont font = GUIStyle.Font;
            float padding = 16f * scale;
            float gap = 10f * scale;
            float width = Math.Min(440f * scale, GameMain.GraphicsWidth - padding * 2f);

            string body = font.WrapText(current.Text, width - padding * 2f);
            float titleHeight = GUIStyle.SubHeadingFont.MeasureString(current.Title).Y;
            float bodyHeight = font.MeasureString(body).Y;
            float height = padding * 2f + titleHeight + bodyHeight + font.MeasureString(continueText).Y + gap * 2f;

            // 优先放在锚点右侧，空间不足时放到左侧。
            float x = anchor.X + 36f * scale;
            if (x + width > GameMain.GraphicsWidth - padding)
            {
                x = anchor.X - 36f * scale - width;
            }

            x = Math.Clamp(x, padding, Math.Max(padding, GameMain.GraphicsWidth - width - padding));
            float y = Math.Clamp(anchor.Y - height * 0.5f, padding,
                Math.Max(padding, GameMain.GraphicsHeight - height - padding));

            var position = new Vector2(x, y);
            var size = new Vector2(width, height);
            GUI.DrawRectangle(batch, position, size, Color.Black * 0.9f, isFilled: true);
            GUI.DrawRectangle(batch, position, size, Color.White * 0.35f);

            var textPosition = position + new Vector2(padding);
            GUIStyle.SubHeadingFont.DrawString(batch, current.Title, textPosition, Color.White);
            textPosition.Y += titleHeight + gap;

            font.DrawString(batch, body, textPosition, Color.White);
            textPosition.Y += bodyHeight + gap;

            font.DrawString(batch, continueText, textPosition, Color.White * 0.5f);
        }
        private static void DrawCentered(SpriteBatch batch, GUIFont font, string text, float x, float y)
        {
            var position = new Vector2(x - font.MeasureString(text).X * 0.5f, y);
            font.DrawString(batch, text, position + Vector2.One * GUI.Scale, Color.Black);
            font.DrawString(batch, text, position, Color.White);
        }
    }
}
