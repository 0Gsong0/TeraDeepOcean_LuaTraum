using Barotrauma.Plugins;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TeraDeepOcean
{
    internal static class TLTutorialSession
    {
        private static GameSession? session;
        private static Action<float>? updateLesson;
        // 当前回合的助理章节，保留引用以便退场时释放配音。
        private static TLAssistantIntro? assistantIntro;
        // 当前回合的武器课，保留引用以便退场时解绑 Esc 事件。
        private static TLWeaponLesson? weaponLesson;

        /// <summary>
        /// 本回合的助理。场景加载前和退出后返回 null。
        /// </summary>
        internal static TLTutorialAssistant? Assistant => assistantIntro?.Assistant;

        internal static bool IsActive =>
            session is { IsRunning: true, RoundEnding: false } &&
            GameMain.GameSession == session &&
            Screen.Selected == GameMain.GameScreen &&
            !GameMain.Instance.LoadingScreenOpen;
        internal static void Init(Harmony harmony)
        {
            TLTutorialHud.Init(harmony);

            harmony.Patch(
                AccessTools.DeclaredMethod(typeof(GameSession), nameof(GameSession.Update),
                    new[] { typeof(float) }),
                postfix: new HarmonyMethod(typeof(TLTutorialSession), nameof(UpdateLesson)));

            Plugin.DebugConsole.RegisterCommand(
                command: "tl_tutorial_test",
                helpMessage: "从主菜单进入武器训练舱。",
                flags: CommandFlags.None,
                onCommandExecuted: _ => Start());
        }
        private static void Start()
        {
            if (Screen.Selected != GameMain.MainMenuScreen ||
                GameMain.NetworkMember is not null ||
                GameMain.GameSession is { IsRunning: true } ||
                GameMain.Instance.LoadingScreenOpen)
            {
                Plugin.DebugConsole.NewMessage("请从单人主菜单启动训练。", Color.OrangeRed);
                return;
            }
            string path = Path.Combine(Plugin.ModDir, "Content", "ModContent", "Sub", "TLTraining.sub");
            if (!File.Exists(path))
            {
                Plugin.DebugConsole.NewMessage($"找不到训练场景：{path}", Color.OrangeRed);
            }
            if (DebugConsole.IsOpen) { DebugConsole.Toggle(); }
            GameMain.Instance.ShowLoading(LoadScene(path), waitKeyHit: false);
        }
        private static IEnumerable<CoroutineStatus> LoadScene(string path)
        {
            // 先给游戏一帧显示载入界面。
            yield return CoroutineStatus.Running;
            GameSession? previousSession = GameMain.GameSession;
            try
            {
                var round = new GameSession(
                    new SubmarineInfo(path), CampaignDataPath.Empty,
                    GameModePreset.TestMode, CampaignSettings.Empty);

                if (round.GameMode is not TestGameMode mode || round.CrewManager is not { } crew)
                {
                    throw new InvalidOperationException("训练回合初始化失败。");
                }

                // 只在这个回合停用原版事件更新，教学步骤由章节代码推进。
                round.EventManager.Enabled = false;
                crew.ClearCharacterInfos();
                crew.AddCharacterInfo(new CharacterInfo(
                    CharacterPrefab.HumanSpeciesName,
                    jobOrJobPrefab: JobPrefab.Prefabs["assistant".ToIdentifier()]));
                mode.OnRoundEnd = LeaveScene;

                GameMain.GameScreen.Select();
                round.StartRound((LevelData?)null, mirrorLevel: false);

                if (Character.Controlled is not { Inventory: not null } player)
                {
                    throw new InvalidOperationException("未生成玩家，请检查 Human 出生点。");
                }

                session = round;
                weaponLesson = new TLWeaponLesson(player);
                assistantIntro = new TLAssistantIntro(player);
                BeginWelcome(assistantIntro, weaponLesson);
            }
            catch (Exception ex)
            {
                Plugin.DebugConsole.NewMessage($"训练场景载入失败：{ex.Message}", Color.OrangeRed);
                if (GameMain.GameSession != previousSession) { LeaveScene(); }
            }
            yield return CoroutineStatus.Success;
        }
        // intro 是欢迎结束后接管流程的助理章节。
        // lesson 是玩家进入训练舱后要开始的武器课。
        private static void BeginWelcome(TLAssistantIntro intro, TLWeaponLesson lesson)
        {
            // remaining 是欢迎标题距离弹出说明框还剩多少秒。
            const float welcomeDuration = 4f;
            float remaining = welcomeDuration;
            TLTutorialHud.SetHeader("欢迎来到泰拉渊洋模组教程", "此教程将为您介绍模组基本操作");
            TLTutorialHud.ClearArrow();
            // 欢迎阶段，每次回合更新只推进倒计时。
            updateLesson = deltaTime =>
            {
                remaining -= deltaTime;
                if (remaining > 0f) { return; }
                // 倒计时到点后解除这个回调，说明框只弹出一次。
                updateLesson = null;
                TLTutorialHud.ShowPanel(
                    anchor: _ => new Vector2(
                        GameMain.GraphicsWidth * 0.3f,
                        GameMain.GraphicsHeight * 0.5f),
                    title: "教程说明",
                    text: "如果看到此框，游戏会被暂停，您可以阅读此框中的说明文字。",
                    onContinue: () =>
                    {
                        // 面板关闭后，换成武器课的标题、箭头和步骤检查。
                        intro.Begin();
                        // frameSeconds 是助理章节本次更新经过的秒数。
                        updateLesson = frameSeconds =>
                        {
                            if (!intro.Update(frameSeconds)) { return; }

                            // 玩家已进武器舱，武器课的 Begin 会把箭头改为指向训练柜。
                            lesson.Begin();
                            updateLesson = lesson.Update;
                        };
                    });
            };
        }
        private static void UpdateLesson(GameSession __instance, float __0)
        {
            if (__instance == session && IsActive) { updateLesson?.Invoke(__0); }
        }
        private static void LeaveScene()
        {
            updateLesson = null;
            session = null;
            // 清掉压弹练习的事件订阅和待展示面板的倒计时。
            weaponLesson?.End();
            weaponLesson = null;
            // 释放教程配音，退出时正在播放的配音也会停止。
            assistantIntro?.Dispose();
            assistantIntro = null;
            TLTutorialHud.Clear();
            Submarine.Unload();
            GameMain.GameSession = null;
            GameMain.MainMenuScreen.ReturnToMainMenu(null!, null!);
        }
    }
}
