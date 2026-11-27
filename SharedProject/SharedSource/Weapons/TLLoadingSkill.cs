using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

namespace TeraDeepOcean
{
    /// <summary>管理装填技能的初始值、压弹耗时和成功压弹后的成长。</summary>
    internal static class TLLoadingSkill
    {
        // 自定义技能标识符，与本地化文件中的 SkillName.tl_loading 对应。
        private static readonly Identifier SkillId = "tl_loading".ToIdentifier();
        // 各职业出生时的初始等级。
        private const float DefaultInitialLevel = 5f;
        private const float SecurityInitialLevel = 15f;
        // 压弹耗时公式的参数。5 级时恰好为目前的 0.8 秒。
        private const float ZeroSkillSeconds = 0.88f;
        private const float SpeedBonusPerLevel = 0.02f;
        // 用来计算速度的等级上限。角色实际技能值由原版管理。
        private const float MaximumSpeedLevel = 100f;
        // 每成功压入一发，交给原版成长公式的基础收益。
        // 原版会按当前等级折算，等级越高，每发获得的技能进度越少。
        private const float BaseGainPerRound = 1.5f;
        /// <summary>覆盖职业创建和读档入口，并处理插件初始化时已经存在的角色。</summary>
        internal static void Init(Harmony harmony)
        {
            // constructors 包含创建新职业、从存档恢复职业等构造入口。
            ConstructorInfo[] constructors = typeof(Job).GetConstructors(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            foreach (ConstructorInfo constructor in constructors)
            {
                harmony.Patch(
                    constructor,
                    postfix: new HarmonyMethod(
                        typeof(TLLoadingSkill),
                        nameof(AfterJobCreated)));
            }
            // 已经创建的角色也补充缺失技能。
            foreach (Character character in Character.CharacterList)
            {
                EnsureInitialSkill(character.Info?.Job);
            }
        }
        /// <summary>职业构造完成后，补充缺失的装填技能。</summary>
        private static void AfterJobCreated(Job __instance)
        {
            EnsureInitialSkill(__instance);
        }
        /// <summary>技能尚不存在时，按职业创建一次初始值。</summary>
        private static void EnsureInitialSkill(Job? job)
        {
            // 通过技能对象是否存在来判断，已有的 0 级也属于有效数据。
            if (job is null || job.GetSkill(SkillId) is not null)
            {
                return;
            }
            // initialLevel 是这次新建技能使用的精确初始等级。
            float initialLevel = job.Prefab.Identifier == "securityofficer" || job.Prefab.Identifier == "TLsafe" ? SecurityInitialLevel : DefaultInitialLevel;
            // 初始化直接写入 Job，避免成长倍率和天赋影响出生数值。
            job.IncreaseSkillLevel(
                SkillId,
                initialLevel,
                increasePastMax: false);
        }
        /// <summary>计算当前角色下一发压弹需要的时间。</summary>
        internal static float GetRoundDuration(Character player)
        {
            // job 提供角色已保存的技能数据。
            Job? job = player.Info?.Job;
            EnsureInitialSkill(job);
            // GetSkillLevel 同时考虑原版临时技能加成。
            // 没有职业资料的角色使用普通初始等级计算。
            float level = job is null
                ? DefaultInitialLevel
                : player.GetSkillLevel(SkillId);
            // 无效等级回退到初始值，速度收益限制在配置范围内。
            level = float.IsFinite(level)
                ? Math.Clamp(level, 0f, MaximumSpeedLevel)
                : DefaultInitialLevel;
            return ZeroSkillSeconds / (1f + level * SpeedBonusPerLevel);
        }
        /// <summary>实际成功压入一发后，由单机或服务器给予技能成长。</summary>
        internal static void OnRoundLoaded(Character player)
        {
            if (GameMain.NetworkMember is { IsClient: true } ||
                player.Removed ||
                player.Info is not { Job: { } } info)
            {
                return;
            }

            EnsureInitialSkill(info.Job);

            // 原版负责等级折算、天赋修正、升级提示和技能同步。
            info.ApplySkillGain(SkillId, BaseGainPerRound);
        }
    }
}
