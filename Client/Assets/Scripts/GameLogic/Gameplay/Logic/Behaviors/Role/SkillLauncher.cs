using GameConf.Gameplay;
using GameLogic.Gameplay.Common;
using System.Collections.Generic;

namespace GameLogic.Gameplay.Logic
{
    /// <summary>
    /// 技能释放校验结果
    /// </summary>
    public enum LAUNCH_RESULT
    {
        /// <summary>
        /// 可以释放
        /// </summary>
        OK = 0,
        /// <summary>
        /// 技能 ID 无效
        /// </summary>
        INVALID,
        /// <summary>
        /// 技能未载入
        /// </summary>
        UNLOADED,
        /// <summary>
        /// 冷却中
        /// </summary>
        COOLDOWN,
        /// <summary>
        /// 条件不满足
        /// </summary>
        COND,
        /// <summary>
        /// 消耗不足
        /// </summary>
        COST,
        /// <summary>
        /// 状态不允许 (例如死亡/受击/其它技能释放中)
        /// </summary>
        STATE,
    }

    /// <summary>
    /// 技能发射器
    /// 负责技能的装载/卸载/释放, 技能的流程表现统一由 Timeline 驱动
    /// </summary>
    public class SkillLauncher : Behavior<SkillLauncherInfo>
    {
        /// <summary>
        /// 默认时间缩放
        /// </summary>
        private static readonly FP DEFAULT_TIMESCALE = FP.One;

        protected override void OnTick(FP tick)
        {
            base.OnTick(tick);
            // 冷却计时, 按逻辑帧步长 (已含 Ticker 缩放) 递减
            var skills = info.loadedskills;
            if (null != skills && 0 != skills.Count)
            {
                for (int i = 0; i < skills.Count; i++)
                {
                    if (false == info.loadedskilldict.TryGetValue(skills[i], out var skillactor)) continue;
                    if (false == stage.SeekBehaviorInfo(skillactor, out SkillInfo skillinfo)) continue;
                    if (skillinfo.cooldown <= FP.Zero) continue;
                    skillinfo.cooldown -= tick;
                    if (skillinfo.cooldown <= FP.Zero) skillinfo.cooldown = FP.Zero;
                }
            }
            // 窗口到期的技能先结算冷却, 必须排在按键之前:
            // BUFF 已在更早的 Tick 扣除本帧时长, 窗口消失后这一帧按键就不该再放出技能
            Settle();
            // 按键触发释放
            LaunchCheck();
            // 释放中的技能, 时间轴播完即视为释放结束
            IsCasting();
        }

        /// <summary>
        /// 载入技能
        /// 同一个技能重复载入会直接返回已存在的技能 Actor
        /// 载入后自动占用一个空闲槽位, 按键即可释放, 无需额外代码
        /// </summary>
        /// <param name="skill">技能 ID</param>
        /// <returns>技能 Actor, 配置不存在或已卸载时返回 0</returns>
        public ulong Load(uint skill)
        {
            return Load(skill, true);
        }

        /// <summary>
        /// 载入技能
        /// 连招的接续技能不占槽位: 只登记到已载入列表, 由窗口 BUFF 触发释放
        /// </summary>
        /// <param name="skill">技能 ID</param>
        /// <param name="occupy">是否占用空闲槽位</param>
        /// <returns>技能 Actor, 配置不存在或已卸载时返回 0</returns>
        private ulong Load(uint skill, bool occupy)
        {
            if (0 == skill) return 0;
            if (false == stage.cache.Valid(actor)) return 0;
            // 已载入, 直接复用 (含同帧内刚卸载尚未回收的)
            if (info.loadedskilldict.TryGetValue(skill, out var exist)) return exist;
            if (false == stage.cfg.location.TbSkillData.TryGetValue((int)skill, out var skilldata)) return 0;

            var skillactor = stage.Spawn(new SkillPrefabInfo
            {
                owner = actor,
                skill = skilldata.Id,
            });

            info.loadedskilldict.Add(skill, skillactor);
            info.loadedskills.Add(skill);
            // 自动占位, 顺序即槽位顺序
            if (occupy) Slot(skill);

            return skillactor;
        }

        /// <summary>
        /// 载入技能并指定槽位
        /// </summary>
        /// <param name="skill">技能 ID</param>
        /// <param name="slot">槽位序号, 见 SKILL_DEFINE.SLOT_INPUTS</param>
        /// <returns>技能 Actor, 槽位越界或配置不存在时返回 0</returns>
        public ulong Load(uint skill, int slot)
        {
            if (0 > slot || SKILL_DEFINE.SLOT_COUNT <= slot) return 0;
            if (0 == Load(skill)) return 0;

            info.slots[slot] = skill;
            info.lastskills[slot] = skill;

            return info.loadedskilldict[skill];
        }

        /// <summary>
        /// 卸载技能
        /// 正在释放中的技能不允许卸载
        /// </summary>
        /// <param name="skill">技能 ID</param>
        public void Unload(uint skill)
        {
            if (false == info.loadedskilldict.TryGetValue(skill, out var skillactor)) return;
            // 释放中的技能, 等管线播完再卸载
            if (info.casting && info.skill == skill) return;

            info.loadedskilldict.Remove(skill);
            info.loadedskills.Remove(skill);
            // 已卸载就不再等它的窗口结算
            info.pendings.Remove(skill);
            // 释放占用的槽位, 连招游标一并清掉
            for (int i = 0; i < info.slots.Length; i++)
            {
                if (info.slots[i] != skill) continue;
                info.slots[i] = 0;
                info.lastskills[i] = 0;
            }

            stage.RmvActor(skillactor);
        }

        /// <summary>
        /// 技能占用槽位
        /// </summary>
        /// <param name="skill">技能 ID</param>
        /// <returns>槽位序号, 已占位返回原槽位, 无空闲槽位返回 -1</returns>
        private int Slot(uint skill)
        {
            for (int i = 0; i < info.slots.Length; i++)
            {
                if (info.slots[i] == skill) return i;
            }

            for (int i = 0; i < info.slots.Length; i++)
            {
                if (0 != info.slots[i]) continue;

                info.slots[i] = skill;
                // 游标先指向起手段, 连招接续时再往后推进
                info.lastskills[i] = skill;

                return i;
            }

            return -1;
        }

        /// <summary>
        /// 查询槽位上的技能
        /// </summary>
        /// <param name="slot">槽位序号</param>
        /// <returns>技能 ID, 空槽位返回 0</returns>
        public uint QuerySlot(int slot)
        {
            if (0 > slot || SKILL_DEFINE.SLOT_COUNT <= slot) return 0;

            return info.slots[slot];
        }

        /// <summary>
        /// 释放技能
        /// 校验通过后切换 CASTING 状态, 并在自己身上挂起技能管线 (Timeline)
        /// 同一条时间轴播完会自动回收, 期间 casting 保持为 true
        /// </summary>
        /// <param name="skill">技能 ID</param>
        /// <returns>YES/NO 是否成功释放</returns>
        public bool Launch(uint skill)
        {
            if (LAUNCH_RESULT.OK != CanLaunch(skill, out _, out var skilldata)) return false;

            // 切换到技能状态, 切换失败 (例如死亡/受击中) 则不能释放
            if (stage.SeekBehavior(actor, out StateMachine machine))
            {
                if (false == machine.TryChangeState(STATE_DEFINE.CASTING)) return false;
            }

            // 扣除消耗
            if (false == Cost(skilldata.Cost))
            {
                // 扣费失败回退状态
                if (null != machine) machine.Break();
                return false;
            }

            info.skill = skill;
            info.casting = true;
            info.timeline = 0;

            // 技能管线, 挂在释放者身上, caster 指向自己
            if (skilldata.Timeline > 0)
            {
                if (null != stage.timeline)
                {
                    var timelineinfo = stage.timeline.Play(actor, skilldata.Timeline, DEFAULT_TIMESCALE, actor);
                    if (null != timelineinfo) info.timeline = timelineinfo.actor;
                }
            }

            // 没有时间轴的技能没有"播完"这个时机, 直接进入结算;
            // 有时间轴的等播完再进 (见 IsCasting), 也就是执行结束才进 CD
            if (0 == info.timeline) Finish(skill);

            return true;
        }

        /// <summary>
        /// 中断当前技能
        /// </summary>
        public void Break()
        {
            if (false == info.casting) return;
            if (stage.SeekBehaviorInfo(info.timeline, out TimelineInfo timelineinfo)) stage.RmvBehaviorInfo(timelineinfo);

            // 中断同样算这次执行结束, 走同一套结算 (有窗口则挂起)
            Finish(info.skill);

            info.skill = 0;
            info.timeline = 0;
            info.casting = false;

            if (false == stage.SeekBehavior(actor, out StateMachine machine)) return;
            if (STATE_DEFINE.CASTING != machine.info.current) return;
            machine.Break();
        }

        /// <summary>
        /// 按键触发释放技能
        /// 遍历槽位, 槽位按键按下即尝试释放该槽位的技能
        /// 新增技能只要 Load 到槽位即可, 不需要再为每个技能新增代码
        /// 注意: 按键判定用的是 press (按住), 释放中 CanLaunch 会拦下重入,
        /// 因此同一次长按只会在一次释放内生效; 如需要"按一次放一次", 应改用按下沿 (wasPressedThisFrame)
        /// 连招窗口例外: 必须重新按下才接续, 一直按着不放不会自动接下一段
        /// </summary>
        private void LaunchCheck()
        {
            if (false == stage.SeekBehavior(actor, out Gamepad gamepad)) return;

            // 先整轮刷新按住状态, 后续中途释放成功 return 也不会漏记其它槽位
            var previous = info.pressed;
            ushort pressed = 0;
            for (int i = 0; i < SKILL_DEFINE.SLOT_COUNT; i++)
            {
                if (gamepad.GetInput(SKILL_DEFINE.SLOT_INPUTS[i]).press) pressed |= (ushort)(1 << i);
            }
            info.pressed = pressed;

            for (int i = 0; i < SKILL_DEFINE.SLOT_COUNT; i++)
            {
                var skill = info.slots[i];
                if (0 == skill) continue;

                var input = gamepad.GetInput(SKILL_DEFINE.SLOT_INPUTS[i]);
                if (false == input.press) continue;

                // 连招窗口: 上一帧也按着说明是按住不放, 不算"再次使用"
                var held = 0 != (previous & (1 << i));
                // 匹配源必须是该槽位"最近一次实际释放"的技能:
                // 接续技能不占槽位 (见 Load(chain, false)), 槽位上永远是起手段,
                // 用槽位技能当匹配源的话第二段之后再也匹配不到窗口
                var source = info.lastskills[i];
                if (0 == source) source = skill;
                if (false == held && Chain(source, out var chain, out var buffid))
                {
                    // 游标先推进到接续段: 无时间轴的技能在 Launch 里就会结算冷却,
                    // 那时要靠游标找回起手技能; 释放失败再回滚
                    var cursor = info.lastskills[i];
                    info.lastskills[i] = chain;
                    // 窗口已被使用: 起手段的挂起作废, 冷却交给接续段结束重新结算;
                    // 必须先摘掉挂起, 否则自接续 (前置与接续是同一个技能) 会被 CanLaunch 拦下
                    Use(source);
                    if (Launch(chain))
                    {
                        // 接续成功, 关掉窗口, 避免窗口期内重复接续
                        RemoveBuff(buffid);
                        return;
                    }
                    info.lastskills[i] = cursor;
                    // 接续没放出来, 窗口还在, 让它继续等下去
                    Finish(source);
                }

                // 窗口还开着说明该接下一段, 当前这一段不能再放一次, 否则按住不放会在窗口期刷技能
                if (HasChain(source)) continue;

                // 窗口已过期, 从槽位技能重新起手
                var last = info.lastskills[i];
                info.lastskills[i] = skill;
                if (Launch(skill)) return;
                info.lastskills[i] = last;
            }
        }

        /// <summary>
        /// 是否正在释放技能
        /// </summary>
        /// <returns>YES/NO</returns>
        public bool IsCasting()
        {
            if (false == info.casting) return false;
            // 无时间轴技能 (配置 Timeline <= 0 或时间轴创建失败), casting 标志还在即视为释放中
            if (0 == info.timeline) return true;
            // 有时间轴: TimelineInfo 被移除说明时间轴已播完, 技能释放结束
            if (stage.SeekBehaviorInfo<TimelineInfo>(info.timeline, out _)) return true;

            // 时间轴播完说明本次执行结束, 此时才进入结算
            Finish(info.skill);

            info.skill = 0;
            info.timeline = 0;
            info.casting = false;

            // 技能结束, 把动画控制权交还状态机
            // 必须显式刷新: 若期间状态一直是 MOVE, TryChangeState 会因状态相同直接返回, 动画将停留在技能动画上
            if (stage.SeekBehavior(actor, out StateMachine machine)) machine.RefreshAnimation();

            return false;
        }

        /// <summary>
        /// 技能执行结束, 进入结算
        /// 还有连招窗口时不立刻进 CD, 先挂起等窗口结果:
        /// 窗口期内进 CD 会把接续段拦下, 也就失去了连招的意义;
        /// 窗口到期仍未使用, 才由 Settle 真正进冷却
        /// </summary>
        /// <param name="skill">本次执行结束的技能 ID</param>
        private void Finish(uint skill)
        {
            if (0 == skill) return;

            if (HasChain(skill))
            {
                var pendings = info.pendings;
                if (null == pendings) return;
                if (false == pendings.Contains(skill)) pendings.Add(skill);

                return;
            }

            Cooldown(skill);
        }

        /// <summary>
        /// 结算窗口已到期的挂起技能
        /// 每帧在按键处理之前调用: 本帧 BUFF 已先行扣时, 窗口消失即视为"没有使用",
        /// 此时才真正进 CD
        /// </summary>
        private void Settle()
        {
            var pendings = info.pendings;
            if (null == pendings || 0 == pendings.Count) return;

            // 倒序遍历: 结算时可能改动同一列表
            for (int i = pendings.Count - 1; i >= 0; i--)
            {
                var skill = pendings[i];
                // 窗口还开着, 继续等
                if (HasChain(skill)) continue;

                pendings.RemoveAt(i);
                Cooldown(skill);
            }
        }

        /// <summary>
        /// 该技能是否正在等窗口结算
        /// </summary>
        /// <param name="skill">技能 ID</param>
        /// <returns>YES/NO</returns>
        private bool Pending(uint skill)
        {
            var pendings = info.pendings;
            if (null == pendings || 0 == pendings.Count) return false;

            return pendings.Contains(skill);
        }

        /// <summary>
        /// 窗口已被接续使用, 取消挂起
        /// 这一段不再等窗口, 冷却交给接续段结束时按新窗口重新结算
        /// </summary>
        /// <param name="skill">挂起的技能 ID</param>
        private void Use(uint skill)
        {
            var pendings = info.pendings;
            if (null == pendings || 0 == pendings.Count) return;

            pendings.Remove(skill);
        }

        /// <summary>
        /// 技能执行结束, 进入冷却
        /// 冷却从执行结束开始算, 而不是从按下的瞬间, 保证"执行完才进 CD";
        /// 连招段不各自进 CD, 统一记在槽位的起手技能上, 且取"最后一段"的冷却配置:
        /// 每打完一段就把起手技能的 CD 重置为这一段的冷却, 打完最后一段即为最终值;
        /// 接续技能自身不进 CD, 它的放行完全由窗口决定, 不受冷却影响
        /// </summary>
        /// <param name="skill">本次执行结束的技能 ID</param>
        private void Cooldown(uint skill)
        {
            if (0 == skill) return;
            // 连招的起手技能 (不在任何连招里时就是自己)
            var entry = Entry(skill);
            if (0 == entry) return;
            if (false == info.loadedskilldict.TryGetValue(entry, out var skillactor)) return;
            if (false == stage.SeekBehaviorInfo(skillactor, out SkillInfo skillinfo)) return;
            if (false == stage.cfg.location.TbSkillData.TryGetValue((int)skill, out var skilldata)) return;

            skillinfo.cooldown = (FP)skilldata.Cooldown;
            skillinfo.duration = (FP)skilldata.Cooldown;
        }

        /// <summary>
        /// 取连招的起手技能: 槽位上装着的那个技能
        /// 连招游标记着该段是从哪个槽位打出来的, 顺着游标找回槽位即可;
        /// 不在任何连招里 (直接按槽位释放) 时返回技能自己
        /// </summary>
        /// <param name="skill">本次执行结束的技能 ID</param>
        /// <returns>起手技能 ID</returns>
        private uint Entry(uint skill)
        {
            if (0 == skill) return 0;

            var slots = info.slots;
            var lastskills = info.lastskills;
            if (null == slots || null == lastskills) return skill;

            for (int i = 0; i < lastskills.Length; i++)
            {
                if (lastskills[i] != skill) continue;
                if (0 == slots[i]) continue;

                return slots[i];
            }

            return skill;
        }

        /// <summary>
        /// 该技能当前是否有连招窗口
        /// </summary>
        /// <param name="skill">技能 ID</param>
        /// <returns>YES/NO</returns>
        private bool HasChain(uint skill)
        {
            if (0 == skill) return false;
            if (false == stage.SeekBehavior(actor, out Buff buff)) return false;

            return 0 != buff.Chain(skill, out _);
        }

        /// <summary>
        /// 取连招窗口上的接续技能
        /// 窗口由 BUFF 承载, 配置里指定"前置技能 → 接续技能";
        /// 用"上一段实际释放的技能 ID"匹配, 槽位随装配顺序变化时依然有效;
        /// 接续技能不占槽位, 首次触发时按需载入
        /// </summary>
        /// <param name="source">上一段实际释放的技能 ID</param>
        /// <param name="skill">接续技能 ID</param>
        /// <param name="buffid">提供窗口的 BUFF ID</param>
        /// <returns>YES/NO</returns>
        private bool Chain(uint source, out uint skill, out int buffid)
        {
            skill = 0;
            buffid = 0;

            if (false == stage.SeekBehavior(actor, out Buff buff)) return false;

            var chain = buff.Chain(source, out buffid);
            if (0 == chain) return false;
            if (false == stage.cfg.location.TbSkillData.TryGetValue((int)chain, out _)) return false;
            if (0 == Load(chain, false)) return false;

            skill = chain;

            return true;
        }

        /// <summary>
        /// 移除连招窗口
        /// </summary>
        /// <param name="buffid">BUFF ID</param>
        private void RemoveBuff(int buffid)
        {
            if (0 == buffid) return;
            if (false == stage.SeekBehavior(actor, out Buff buff)) return;

            buff.Remove(buffid);
        }

        /// <summary>
        /// 查询技能冷却剩余时间
        /// </summary>
        /// <param name="skill">技能 ID</param>
        /// <returns>剩余冷却, 未载入返回 0</returns>
        public FP QueryCooldown(uint skill)
        {
            if (false == info.loadedskilldict.TryGetValue(skill, out var skillactor)) return FP.Zero;
            if (false == stage.SeekBehaviorInfo(skillactor, out SkillInfo skillinfo)) return FP.Zero;

            return skillinfo.cooldown;
        }

        /// <summary>
        /// 查询技能是否可用
        /// </summary>
        /// <param name="skill">技能 ID</param>
        /// <returns>YES/NO</returns>
        public bool CanLaunch(uint skill)
        {
            return LAUNCH_RESULT.OK == CanLaunch(skill, out _, out _);
        }

        /// <summary>
        /// 技能释放校验, 所有校验集中在此处, 便于 AI/UI 复用
        /// </summary>
        /// <param name="skill">技能 ID</param>
        /// <param name="skillinfo">技能运行时信息</param>
        /// <param name="skilldata">技能静态配置</param>
        /// <returns>校验结果, OK 表示可以释放</returns>
        public LAUNCH_RESULT CanLaunch(uint skill, out SkillInfo skillinfo, out SkillData skilldata)
        {
            skillinfo = null;
            skilldata = null;

            if (0 == skill) return LAUNCH_RESULT.INVALID;
            if (false == stage.cache.Valid(actor)) return LAUNCH_RESULT.INVALID;
            // 已经有技能在释放中, 不允许打断
            if (info.casting) return LAUNCH_RESULT.STATE;
            if (false == info.loadedskilldict.TryGetValue(skill, out var skillactor)) return LAUNCH_RESULT.UNLOADED;
            if (false == stage.SeekBehaviorInfo(skillactor, out skillinfo)) return LAUNCH_RESULT.UNLOADED;
            if (skillinfo.cooldown > FP.Zero) return LAUNCH_RESULT.COOLDOWN;
            // 窗口期内本段还没结算, 视为不可用 (窗口只放行接续段)
            if (Pending(skill)) return LAUNCH_RESULT.COOLDOWN;
            if (false == stage.cfg.location.TbSkillData.TryGetValue((int)skill, out skilldata)) return LAUNCH_RESULT.INVALID;
            if (false == CheckCond(skilldata.Cond)) return LAUNCH_RESULT.COND;
            if (false == Cost(skilldata.Cost)) return LAUNCH_RESULT.COST;
            // 释放状态是否可进入
            if (stage.SeekBehavior(actor, out StateMachine machine))
            {
                if (false == machine.QueryPassState(STATE_DEFINE.CASTING)) return LAUNCH_RESULT.STATE;
            }

            return LAUNCH_RESULT.OK;
        }

        /// <summary>
        /// 校验释放条件
        /// </summary>
        /// <param name="cond">条件</param>
        /// <returns>YES/NO</returns>
        private bool CheckCond(SkillCond cond)
        {
            // 没有条件配置视为无条件
            if (null == cond) return true;

            if (cond is RoleResourceCond resourcecond) return CheckRoleResource(resourcecond.Fixed, resourcecond.Percent);

            return true;
        }

        /// <summary>
        /// 扣除释放消耗
        /// 注意: 此方法会被 CanLaunch 用于校验, 不具备扣减副作用
        /// </summary>
        /// <param name="cost">消耗</param>
        /// <returns>YES/NO</returns>
        private bool Cost(SkillCost cost)
        {
            // 没有消耗配置视为无消耗
            if (null == cost) return true;

            // TODO 属性系统 (Attribute) 尚未落地, 暂时只做校验不做扣减
            if (cost is RoleResourceCost resourcecost) return CheckRoleResource(resourcecost.Fixed, resourcecost.Percent);

            return true;
        }

        /// <summary>
        /// 校验资源条件
        /// </summary>
        /// <param name="fixedvalue">固定值</param>
        /// <param name="percent">百分比</param>
        /// <returns>YES/NO</returns>
        private bool CheckRoleResource(Dictionary<RoleAttr, int> fixedvalue, Dictionary<RoleAttr, int> percent)
        {
            // TODO 属性系统 (Attribute) 尚未落地, 暂时视为条件恒成立
            if (null == fixedvalue) return true;

            return true;
        }
    }
}
