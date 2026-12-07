using GameLogic.Gameplay.Common;
using System.Collections.Generic;

namespace GameLogic.Gameplay.Logic
{
    /// <summary>
    /// 技能发射器信息
    /// </summary>
    public class SkillLauncherInfo : BehaviorInfo
    {
        /// <summary>
        /// 正在进行的技能 ID
        /// </summary>
        public uint skill { get; set; }

        /// <summary>
        /// 是否有技能在释放中
        /// </summary>
        public bool casting { get; set; }

        /// <summary>
        /// 技能管线
        /// </summary>
        public ulong timeline { get; set; }

        /// <summary>
        /// 技能列表
        /// </summary>
        public List<uint> loadedskills { get; set; }

        /// <summary>
        /// 技能字典, 键为技能 id, 值为技能actor
        /// </summary>
        public Dictionary<uint, ulong> loadedskilldict { get; set; }

        /// <summary>
        /// 技能槽位表, 下标为槽位序号, 值为技能 ID (0 表示该槽位没有技能)
        /// 按键与槽位一一对应, 见 SKILL_DEFINE.SLOT_INPUTS
        /// </summary>
        public uint[] slots { get; set; }

        /// <summary>
        /// 上一帧的按键按住状态 (位掩码, 下标即槽位)
        /// 连招窗口需要区分"再次按下"与"一直按着", 摇杆输入只有 press 语义, 这里自己记一帧
        /// </summary>
        public ushort pressed { get; set; }

        /// <summary>
        /// 各槽位的连招游标, 下标为槽位序号, 值为该槽位最近一次实际释放的技能 ID
        /// 接续技能不占槽位, 槽位上永远是起手段, 所以连招窗口的匹配源必须用这里的游标
        /// 窗口自然到期后 Chain 匹配不到, 会自动回落到槽位技能重新起手
        /// </summary>
        public uint[] lastskills { get; set; }

        /// <summary>
        /// 等待窗口到期再结算冷却的技能 ID
        /// 一段打完时如果连招窗口还开着, 先挂在这里不进 CD;
        /// 窗口被接续消耗则移除, 窗口自然到期仍未使用才真正进冷却 (见 SkillLauncher.Settle)
        /// </summary>
        public List<uint> pendings { get; set; }

        protected override void OnReady()
        {
            skill = 0;
            timeline = 0;
            casting = false;
            pressed = 0;
            loadedskills = ObjectCache.Ensure<List<uint>>();
            loadedskilldict = ObjectCache.Ensure<Dictionary<uint, ulong>>();
            pendings = ObjectCache.Ensure<List<uint>>();
            slots = new uint[SKILL_DEFINE.SLOT_COUNT];
            lastskills = new uint[SKILL_DEFINE.SLOT_COUNT];
        }

        protected override void OnReset()
        {
            skill = 0;
            timeline = 0;
            casting = false;
            pressed = 0;
            loadedskills.Clear();
            ObjectCache.Set(loadedskills);
            loadedskilldict.Clear();
            ObjectCache.Set(loadedskilldict);
            pendings.Clear();
            ObjectCache.Set(pendings);
            System.Array.Clear(slots, 0, slots.Length);
            System.Array.Clear(lastskills, 0, lastskills.Length);
        }

        protected override BehaviorInfo OnClone()
        {
            var clone = ObjectCache.Ensure<SkillLauncherInfo>();
            clone.Ready(actor);
            clone.skill = skill;
            clone.casting = casting;
            clone.timeline = timeline;
            clone.pressed = pressed;
            clone.loadedskills.AddRange(loadedskills);
            foreach (var kv in loadedskilldict) clone.loadedskilldict.Add(kv.Key, kv.Value);
            clone.pendings.AddRange(pendings);
            System.Array.Copy(slots, clone.slots, slots.Length);
            System.Array.Copy(lastskills, clone.lastskills, lastskills.Length);

            return clone;
        }

    }
}