using Barotrauma.Sounds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TeraDeepOcean
{
    internal sealed class TLAssistantIntro : IDisposable
    {
        // 助理所属的 NPCSet，以及她在该集合中的预设 ID。
        private const string NpcSetId = "tl_tutorial";
        private const string AssistantNpcId = "tl_tutorial_assistant";

        // 放在两个出生点上的编辑器标签。
        private const string SpawnMarkerTag = "tl_tutorial_assistant_spawn";
        private const string DestinationMarkerTag = "tl_tutorial_weapon_destination";

        // 同时显示在气泡和无线电聊天栏中的文字。
        private const string IntroLine = "你好啊，我是豹，接下来我会亲自带你完成入职训练！\n机灵点...浑身冒傻气...\n第一节课，我来教你怎么压子弹吧...\n真不敢相信你是怎么在这鬼地方活到现在的...";
        // 即使缺少配音，玩家也至少有这么多秒阅读台词。
        private const float MinimumBriefingSeconds = 2.5f;

        // 看到这个角色走进目标舱室时，结束欢迎室章节。
        private readonly Character player;
        // 开场和后续章节共用的助理实例。
        internal TLTutorialAssistant Assistant { get; }
        // 武器训练舱内的禁用出生点，用作助理的移动终点。
        private readonly WayPoint destinationMarker;
        // 武器训练舱的 Hull，用来判断玩家是否已经进舱。
        private readonly Hull weaponHull;
        // 进入教程时预载的配音。文件缺失或音频关闭时可以为 null。
        private readonly Sound? voice;
        // 台词播出后，还要等多少秒才开始走。
        private float briefingTimeLeft;
        // 记录移动任务是否已下发，避免每帧重建寻路目标。
        private bool guiding;
        // player 是这一回合由玩家控制的训练角色。
        internal TLAssistantIntro(Character player)
        {
            this.player = player;
            // spawnMarker 是助理在欢迎室的出生和等候位置。
            WayPoint spawnMarker = FindMarker(SpawnMarkerTag);
            destinationMarker = FindMarker(DestinationMarkerTag);

            // spawnHull 是助理起点所在的欢迎室。
            Hull spawnHull = Hull.FindHull(spawnMarker.WorldPosition)
                ?? throw new InvalidOperationException("助理出生点必须放在舱室内。");
            // weaponHull 是玩家走进去后开始武器课的舱室。
            weaponHull = Hull.FindHull(destinationMarker.WorldPosition)
                ?? throw new InvalidOperationException("武器训练终点必须放在舱室内。");
            if (spawnHull == weaponHull)
            {
                throw new InvalidOperationException("欢迎室和武器训练室需要使用两个 Hull。");
            }

            // prefab 提供这位助理的角色资料和物品预设。
            HumanPrefab prefab = NPCSet.Get(NpcSetId.ToIdentifier(), AssistantNpcId.ToIdentifier(), false)
                ?? throw new InvalidOperationException($"找不到教程助理预设 {NpcSetId}/{AssistantNpcId}。");
            // info 保存本次生成的角色姓名、外观、职业和队伍。
            CharacterInfo info = prefab.CreateCharacterInfo();
            info.TeamID = player.TeamID;

            // assistant 是本回合中实际生成的人类 NPC。
            Character assistant = Character.Create(
                CharacterPrefab.HumanSpeciesName,
                spawnMarker.WorldPosition,
                ToolBox.RandomSeed(8),
                info,
                hasAi: true,
                createNetworkEvent: false,
                spawnInitialItems: false)
                ?? throw new InvalidOperationException("无法生成教程助理。");
            assistant.TeamID = player.TeamID;
            assistant.HumanPrefab = prefab;
            assistant.Enabled = true;
            Assistant = new TLTutorialAssistant(assistant);
            prefab.InitializeCharacter(assistant);
            prefab.GiveItems(assistant, spawnHull.Submarine, spawnPoint: null, createNetworkEvents: false);
            // 欢迎标题和初始面板展示期间，让助理留在出生位置附近。
            Assistant.WalkTo(spawnMarker.WorldPosition, spawnHull);
            // voicePath 是配音在已安装模组目录中的实际路径。
            string voicePath = Path.Combine(Plugin.ModDir, "Content", "Sounds", "Other", "哈气.ogg");
            voice = File.Exists(voicePath) ? GameMain.SoundManager.LoadSound(voicePath) : null;
        }
        // 欢迎面板被玩家关闭时调用一次。
        internal void Begin()
        {
            // voiceSeconds 是开场配音时长。台词播完后再让助理迈步。
            float voiceSeconds = Assistant.Speak(IntroLine, voice);
            briefingTimeLeft = Math.Max(MinimumBriefingSeconds, voiceSeconds);
            TLTutorialHud.SetHeader("训练助理", "这是你的训练助理，请跟着她完成入门教程。");
            TLTutorialHud.SetArrow(GetArrowTarget, "跟随训练助理");
        }
        // deltaTime 是本次教程更新经过的秒数。
        // 返回 true 表示可以切换到武器课。
        internal bool Update(float deltaTime)
        {
            if (!guiding)
            {
                briefingTimeLeft -= deltaTime;
                if (briefingTimeLeft > 0f) { return false; }

                guiding = true;
                Assistant.WalkTo(destinationMarker.WorldPosition, weaponHull);
            }
            // 用玩家进舱作为切换条件。助理先到会等候，玩家先到也可以继续。
            return player.CurrentHull == weaponHull;
        }

        // camera 把助理或目标物品的世界绘制坐标转换为屏幕坐标。
        private Vector2? GetArrowTarget(Camera camera)
        {
            // assistant 是箭头当前跟随的 NPC。
            Character assistant = Assistant.Character;
            if (assistant.Removed)
            {
                return destinationMarker.Removed
                    ? null
                    : camera.WorldToScreen(destinationMarker.DrawPosition);
            }

            // screenPosition 是助理在当前画面上的绘制位置。
            Vector2 screenPosition = camera.WorldToScreen(assistant.DrawPosition);
            return screenPosition - new Vector2(0f, 48f * GUI.Scale);
        }
        private static WayPoint FindMarker(string tag)
        {
            Identifier id = tag.ToIdentifier();
            return MapEntity.MapEntityList.OfType<WayPoint>()
                .FirstOrDefault(waypoint =>
                    !waypoint.Removed&&
                    waypoint.Submarine == Submarine.MainSub&&
                    waypoint.SpawnType.HasFlag(SpawnType.Disabled)&&
                    waypoint.Tags.Contains(id))
                ?? throw new InvalidOperationException($"教程场景缺少标签为 {tag} 的禁用出生点。");
        }
        // 退出教程时释放配音。助理随本回合一起卸载。
        public void Dispose()
        {
            voice?.Dispose();
        }
    }
}
