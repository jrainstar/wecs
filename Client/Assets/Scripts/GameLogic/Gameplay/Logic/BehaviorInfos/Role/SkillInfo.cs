using GameLogic.Gameplay.Common;

namespace GameLogic.Gameplay.Logic
{
    /// <summary>
    /// 技能信息
    /// </summary>
    public class SkillInfo : BehaviorInfo
    {
        /// <summary>
        /// 技能 ID
        /// </summary>
        public int id { get; set; }

        /// <summary>
        /// 拥有者
        /// </summary>
        public ulong owner { get; set; }

        /// <summary>
        /// 技能冷却剩余时长
        /// </summary>
        public FP cooldown { get; set; }

        /// <summary>
        /// 本次进冷却的总时长
        /// 连招时取"最后一段"的冷却, 与 cooldown 的赋值同源, UI 按它算进度条
        /// </summary>
        public FP duration { get; set; }

        protected override void OnReady()
        {
            OnReset();
        }

        protected override void OnReset()
        {
            id = 0;
            owner = 0;
            cooldown = 0;
            duration = 0;
        }

        protected override BehaviorInfo OnClone()
        {
            var clone = ObjectCache.Ensure<SkillInfo>();
            clone.Ready(actor);

            clone.id = id;
            clone.owner = owner;
            clone.cooldown = cooldown;
            clone.duration = duration;

            return clone;
        }

    }
}