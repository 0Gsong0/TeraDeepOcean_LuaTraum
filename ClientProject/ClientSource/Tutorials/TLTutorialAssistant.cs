using Barotrauma.Networking;
using Barotrauma.Sounds;

namespace TeraDeepOcean
{
    /// <summary>供教程各章节操作同一位助理。</summary>
    internal sealed class TLTutorialAssistant
    {
        // 原版人类 AI 的任务管理器，负责执行和替换移动命令。
        private readonly AIObjectiveManager objectives;

        // 回合内已生成的助理，用于绘制箭头或读取她的当前位置。
        internal Character Character { get; }

        // character 是由教程回合生成的助理角色。
        internal TLTutorialAssistant(Character character)
        {
            Character = character;
            // ai 提供这位助理的原版寻路和任务管理。
            if (character.AIController is not HumanAIController ai)
            {
                throw new InvalidOperationException("教程助理必须使用人类 AI。");
            }
            objectives = ai.ObjectiveManager;
        }

        // text 是气泡和无线电聊天使用的台词。voice 是调用方预载和管理的可选配音。
        // 返回配音时长（秒），供章节安排接下来的动作。
        internal float Speak(string text, Sound? voice = null, float volume = 1f)
        {
            if (Character.Removed) { return 0f; }

            // channel 决定聊天消息类型和气泡颜色。
            const ChatMessageType channel = ChatMessageType.Radio;
            // crew 提供当前单人回合的原版聊天入口。
            if (GameMain.GameSession?.CrewManager is { IsSinglePlayer: true } crew)
            {
                crew.AddSinglePlayerChatMessage(Character.Name, text, channel, Character);
            }
            Character.ShowSpeechBubble(ChatMessage.MessageColor[(int)channel], text);
            // 静音时仍显示台词，返回 0 让章节无需等待配音时长。
            if (voice is null || !float.IsFinite(volume) || volume <= 0f) { return 0f; }
            // gain 只影响这一次播放，保留音频资源本身的 BaseGain。
            float gain = voice.BaseGain * Math.Min(volume, 10f);
            voice?.Play(gain);
            return (float)(voice?.DurationSeconds ?? 0d);
        }

        // worldPosition 是目标的世界坐标，hull 是该位置所在的舱室。
        // 助理走到目标附近后等候，直到有新的移动命令。
        internal void WalkTo(Vector2 worldPosition, Hull hull)
        {
            if (Character.Removed) { return; }

            // target 把世界坐标转换成原版人类 AI 可以使用的位置目标。
            var target = new OrderTarget(worldPosition, hull);
            // order 是持续生效的步行任务。
            var order = new AIObjectiveGoTo(
                target, Character, objectives, repeat: true, getDivingGearIfNeeded: false)
            {
                CloseEnough = 70f,
                ForceWalkPermanently = true,
                SpeakIfFails = false,
                FaceTargetOnCompleted = false,
                // 隔着墙靠近目标时，仍需要先进入目标舱室。
                requiredCondition = () => Character.CurrentHull == hull
            };
            objectives.SetForcedOrder(order);
        }
    }
}
