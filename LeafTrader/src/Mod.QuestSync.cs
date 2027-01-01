using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Callbacks;
using SPTarkov.Server.Core.Helpers.Quest;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Match;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.InRaid;
using SPTarkov.Server.Core.Services.Commerce;
using System.Threading;

namespace LeafTrader;

/// <summary>
/// 任务状态收敛层：完全照 Aster 的 SyncStoryNotesPatch / SyncStoryNotesCallbackPatch / SyncQuestStateChangePatch。
/// 只在服务端做幂等写入（只提升不回退），不依赖客户端 instantComplete：
///   1) /client/quest/list 前缀收敛 → 本次返回的任务列表就带上收敛后的状态；
///   2) QuestHelper.UpdateQuestState 后缀收敛 → 状态变更事件的增量里立刻带上后续阶段。
/// 章节详情页的内容来自 pmc.QuestNotes[笔记id]=true，Aster 就是靠这一条把章节笔记点亮，Leaf 此前缺失。
/// </summary>
internal static class LeafQuestSync
{
    // Leaf 自己的 id 前缀（与 Mod.Quests.cs 的 LeafIdPrefix 一致），只处理本 mod 的任务
    private const string LeafIdPrefix = "65a00000000000000000f";

    // 与 Mod.Quests.cs 中的常量保持一致（那边是 private，这里按同一套 ID 规则重复声明）
    private const string ChapterId = "65a00000000000000000f000";
    private const string MarkerId = "65a00000000000000000f001";
    private const string RegisterId = "65a00000000000000000f011";
    private const string Stage1Id = "65a00000000000000000f002";
    private const string Stage2Id = "65a00000000000000000f003";
    private const string Stage3Id = "65a00000000000000000f004";
    private const string Stage4Id = "65a00000000000000000f005";
    private const string ChapterNote1Id = "65a00000000000000000f030";
    private const string ChapterNote2Id = "65a00000000000000000f031";
    private const string ChapterNote3Id = "65a00000000000000000f032";
    private const string ChapterNote4Id = "65a00000000000000000f033";
    private const string NoteTpl = "65a00000000000000000f020";
    private const string TraderId = "65a0000000000000000000e9";
    private const string Quest211Id = "65a00000000000000000f006";

    // ==================== （v2.4.6 已回退：q232 邀请兜底 / 对讲机收纳迁移）====================
    // 邀请兜底经实测无效且用户裁定放弃（原生客户端行为）；对讲机绑入章节二阶段2 FindItem 目标后
    // 由原生任务物品链接管（静态刷点 + 战局任务栏 + 撤离进藏身处任务收纳），服务器不再做任何迁移。

    // 章节二「遗弃者们」（与章节一同套 ID 规则）
    private const string Chapter2Id = "65a00000000000000000f012";
    private const string Register2Id = "65a00000000000000000f013";
    private const string Marker2Id = "65a00000000000000000f014";
    private const string Chapter2StageId = "65a00000000000000000f015";
    private const string Chapter2Note1Id = "65a00000000000000000f034";
    private const string Note2Tpl = "65a00000000000000000f021";

    // ===== v2.3.0（Leaf.txt 12-04 版）=====
    private const string Stage5Id = "65a00000000000000000f055";
    private const string Stage6Id = "65a00000000000000000f056";
    private const string Chapter2Stage2Id = "65a00000000000000000f057";
    private const string Chapter2Stage3Id = "65a00000000000000000f058";
    private const string Chapter2Stage4Id = "65a00000000000000000f059";
    private const string ChapterNote5Id = "65a00000000000000000f035";
    private const string ChapterNote6Id = "65a00000000000000000f036";
    private const string Chapter2Note2Id = "65a00000000000000000f037";
    private const string Chapter2Note3Id = "65a00000000000000000f038";
    private const string Chapter2Note4Id = "65a00000000000000000f039";
    private const string Quest225Id = "65a00000000000000000f04a";
    private const string Quest232Id = "65a00000000000000000f051";
    private const string Quest233Id = "65a00000000000000000f052";
    private const string LanternNoteTpl = "65a00000000000000000f02c";
    private const string SerumType2Tpl = "65a00000000000000000f02d";
    private const string SerumLegacyTpl = "65a00000000000000000f02e";
    // v2.3.1：q233 前置标记
    private const string SerumFoundVar = "65a00000000000000000f1e1";
    // v2.7.0：q233 两个交付选项的 needVar 标记（按当前库存每次写 1/0）
    private const string SerumLegacyHeldVar = "65a00000000000000000f1e6";
    private const string SerumType2HeldVar = "65a00000000000000000f1e7";
    // v2.3.2：q233 血清门控任务（隐身，恒 Started，承载单目标交付条件供对话选项精确门控；
    // 与 Mod.Quests.cs 的 Q233Gate* 常量同值）
    private const string Q233GateLegacyQuestId = "65a00000000000000000f1e2";
    private const string Q233GateType2QuestId = "65a00000000000000000f1e3";

    // v2.6.0：12.17 版章节一 阶段7/8、章节二 阶段5/6 与结局 flag（与 Mod.Quests_1217.cs 同值）
    private const string Stage7Id = "65a00000000000000000f072";
    private const string Stage8Id = "65a00000000000000000f073";
    private const string Chapter2Stage5Id = "65a00000000000000000f074";
    private const string Chapter2Stage6Id = "65a00000000000000000f075";
    private const string ChapterNote7Id = "65a00000000000000000f076";
    private const string ChapterNote8Id = "65a00000000000000000f077";
    private const string Chapter2Note5Id = "65a00000000000000000f078";
    private const string Chapter2Note6Id = "65a00000000000000000f079";
    private const string Quest249Id = "65a00000000000000000f071";
    private const string Chapter1EndVar = "65a00000000000000000f099";

    // 12.24：章节二阶段7/笔记7、渊海歌 q261、Leaf 剧情 flag、分支落定变量、跨 mod 的 Aster q260
    private const string Chapter2Stage7Id = "65a00000000000000000f07a";
    private const string Chapter2Note7Id = "65a00000000000000000f07b";
    private const string Quest261SeaId = "65a00000000000000000f07c";
    private const string FlagOathVar = "65a00000000000000000f090";
    private const string FlagFinalPathVar = "65a00000000000000000f093";
    private const string FlagSerumLegacyVar = "65a00000000000000000f094";
    private const string FlagLeafBranchVar = "65a00000000000000000f0b0";
    // v2.6.5：Lantern 消息栏首条消息（章节二阶段2完成/拿到对讲机后发送一次）标记变量
    private const string FlagLanternMessageVar = "65a00000000000000000f0b6";
    private const string AsterQuest40Id = "65a000000000000000000434"; // 春日
    private const string AsterQuest260Id = "65a00000000000000000043f";
    private const string AsterQuest262Id = "65a00000000000000000043e";
    private const string AsterQuest263Id = "65a00000000000000000043d"; // 靡靡之音
    private const string Quest264Id = "65a00000000000000000f07d"; // 般若
    private const string Quest248Id = "65a00000000000000000f070";
    private const string ChapterEndNote1Id = "65a00000000000000000f07e";
    private const string ChapterEndNote2Id = "65a00000000000000000f07f";
    private const string AchFireTriggerQuestId = "65a00000000000000000f0c0";
    private const string AchFlowerRainTriggerQuestId = "65a00000000000000000f0c1";

    internal static void Converge(MongoId sessionId)
    {
        PmcData? pmc = LeafTraderLoad.ProfileHelper?.GetPmcProfile(sessionId);
        Converge(pmc, sessionId);
    }

    internal static void Converge(PmcData? pmc, MongoId? knownSessionId = null)
    {
        if (pmc == null)
        {
            return;
        }
        try
        {
            pmc.Quests ??= new List<QuestStatus>();

            // 拾取判定：字条已完成环写入 CompletableItems，或字条还在 PMC 库存里。
            // 命中即服务端幂等收敛：登记环/标记环置 Success，章节容器 + 阶段1 置 Started，点亮阶段1 笔记。
            // 自定义章节不是服务端硬编码的 guide 章节，必须由收敛层把章节容器写进 profile.Quests，
            // 否则 ResolveChapterStatus 会因章节未 Started 把阶段任务整条隐藏（章节环形死锁）。
            bool noteCollected = HasNote(pmc, NoteTpl)
                || (pmc.CompletableItems != null
                    && pmc.CompletableItems.TryGetValue(new MongoId(NoteTpl), out bool completable)
                    && completable);

            if (noteCollected)
            {
                EnsureStatus(pmc, RegisterId, QuestStatusEnum.Success);
                EnsureStatus(pmc, MarkerId, QuestStatusEnum.Success);
                EnsureStatus(pmc, ChapterId, QuestStatusEnum.Started);
                EnsureStatus(pmc, Stage1Id, QuestStatusEnum.Started);
                MarkNote(pmc, ChapterNote1Id);
            }
            else
            {
                // 未拾取：登记环（FindItem 字条目标）保持 Started，作为战局内指引标记的确定性来源，
                // 不依赖 QuestHelper 的动态求值/商人信息门，避免战前列表里找不到字条目标。
                EnsureStatus(pmc, RegisterId, QuestStatusEnum.Started);
            }

            QuestStatusEnum s1 = StatusOf(pmc, Stage1Id);
            if (s1 >= QuestStatusEnum.Started)
            {
                // 阶段1 Started → 章节容器 Started，并点亮阶段1 的章节笔记（Aster 同款）
                EnsureStatus(pmc, ChapterId, QuestStatusEnum.Started);
                MarkNote(pmc, ChapterNote1Id);
            }

            // 3. 后续阶段按状态点亮各自的章节笔记
            if (StatusOf(pmc, Stage2Id) >= QuestStatusEnum.Started) MarkNote(pmc, ChapterNote2Id);
            if (StatusOf(pmc, Stage3Id) >= QuestStatusEnum.Started) MarkNote(pmc, ChapterNote3Id);
            if (StatusOf(pmc, Stage4Id) >= QuestStatusEnum.Started) MarkNote(pmc, ChapterNote4Id);
            // v2.3.0：阶段5/6 笔记
            if (StatusOf(pmc, Stage5Id) >= QuestStatusEnum.Started) MarkNote(pmc, ChapterNote5Id);
            if (StatusOf(pmc, Stage6Id) >= QuestStatusEnum.Started) MarkNote(pmc, ChapterNote6Id);

            // 4. 商人解锁：阶段1 完成 或 进入阶段2，任一命中即解锁 Leaf 商人；解锁后 211 留在 AvailableForStart，
            //    由玩家在对话里点 AcceptQuest 正式接取（不自动置 Started，保证 f400 接取分支 [Locked, AvailableForStart] 能命中）。
            bool stage1Done = StatusOf(pmc, Stage1Id) == QuestStatusEnum.Success;
            bool stage2Entered = StatusOf(pmc, Stage2Id) >= QuestStatusEnum.Started;
            if (stage1Done || stage2Entered)
            {
                EnsureTraderUnlocked(pmc);
                EnsureStatus(pmc, Quest211Id, QuestStatusEnum.AvailableForStart);
            }

            // 4. 章节一章节容器的 Success 判定改到 v2.6.0 的 8 阶段收敛块（阶段8 完成才算章节完成）

            // ===== 章节二「遗弃者们」：与章节一同一套收敛逻辑（登记环/标记环/章节容器/阶段/笔记）=====
            bool note2Collected = HasNote(pmc, Note2Tpl)
                || (pmc.CompletableItems != null
                    && pmc.CompletableItems.TryGetValue(new MongoId(Note2Tpl), out bool completable2)
                    && completable2);

            if (note2Collected)
            {
                EnsureStatus(pmc, Register2Id, QuestStatusEnum.Success);
                EnsureStatus(pmc, Marker2Id, QuestStatusEnum.Success);
                EnsureStatus(pmc, Chapter2Id, QuestStatusEnum.Started);
                EnsureStatus(pmc, Chapter2StageId, QuestStatusEnum.Started);
                MarkNote(pmc, Chapter2Note1Id);
            }
            else
            {
                EnsureStatus(pmc, Register2Id, QuestStatusEnum.Started);
            }

            if (StatusOf(pmc, Chapter2StageId) >= QuestStatusEnum.Started)
            {
                EnsureStatus(pmc, Chapter2Id, QuestStatusEnum.Started);
                MarkNote(pmc, Chapter2Note1Id);
            }

            // v2.3.0：章节2 阶段2/3/4 笔记
            if (StatusOf(pmc, Chapter2Stage2Id) >= QuestStatusEnum.Started) MarkNote(pmc, Chapter2Note2Id);
            // v2.6.5：章节二阶段2（拿到对讲机）完成后，Lantern 在玩家消息栏发一条 ······，让 Lantern 出现在消息列表
            EnsureLanternRadioMessage(pmc);
            if (StatusOf(pmc, Chapter2Stage3Id) >= QuestStatusEnum.Started) MarkNote(pmc, Chapter2Note3Id);
            if (StatusOf(pmc, Chapter2Stage4Id) >= QuestStatusEnum.Started) MarkNote(pmc, Chapter2Note4Id);

            // v2.3.0：章节2 容器 Success 改为末阶段（12.24 起为阶段7）Success，见下方 v2.6.0 / 12.24 收敛块

            // ===== v2.3.0：q232 无线电呼叫开启判定 =====
            // 文档：找到Lantern留下的字条并且完成 q225 之后开启（FindItem 无法做 AFS，收敛层判定持有）
            bool lanternNoteFound = HasNote(pmc, LanternNoteTpl)
                || (pmc.CompletableItems != null
                    && pmc.CompletableItems.TryGetValue(new MongoId(LanternNoteTpl), out bool lanternCompletable)
                    && lanternCompletable);
            bool q225Success = StatusOf(pmc, Quest225Id) == QuestStatusEnum.Success;
            if (lanternNoteFound && q225Success)
            {
                EnsureStatus(pmc, Quest232Id, QuestStatusEnum.AvailableForStart);
            }

            // ===== v2.7.0：q233 血清持有标记（按当前库存每次写 1/0，不再粘滞）=====
            // 两个 needVar 分别控制 q233 对话里的两个交付选项：持有哪种只显示哪种，都未持有则都不显示。
            bool hasType2 = HasNote(pmc, SerumType2Tpl);
            bool hasLegacy = HasNote(pmc, SerumLegacyTpl);
            pmc.Variables ??= new Dictionary<MongoId, int>();
            pmc.Variables[new MongoId(SerumLegacyHeldVar)] = hasLegacy ? 1 : 0;
            pmc.Variables[new MongoId(SerumType2HeldVar)] = hasType2 ? 1 : 0;
            pmc.Variables[new MongoId(SerumFoundVar)] = (hasType2 || hasLegacy) ? 1 : 0;

            // ===== v2.6.6：移除已废弃的五件信物隐藏任务（f0b1~f0b5）=====
            // 旧存档里可能还留有这些任务条目；模板已删除，这里主动清理，避免残留失效 qid。
            if (pmc.Quests != null && pmc.Quests.Count > 0)
            {
                int removed = pmc.Quests.RemoveAll(q =>
                    (string)q.QId == "65a00000000000000000f0b1"
                    || (string)q.QId == "65a00000000000000000f0b2"
                    || (string)q.QId == "65a00000000000000000f0b3"
                    || (string)q.QId == "65a00000000000000000f0b4"
                    || (string)q.QId == "65a00000000000000000f0b5");
                if (removed > 0)
                {
                    LeafTraderLoad.Logger?.Info("[Leaf] 已清理旧版信物隐藏任务记录 " + removed + " 条");
                }
            }

            // ===== v2.3.2：q233 血清门控任务恒置 Started（隐身，不显示在任何列表）=====
            // 对话选项的 HasItemForHandover 门控按"门控任务 AFF 条件 vs 当前库存"实时评估，
            // 任务本体必须始终可解析，因此无条件保持 Started。
            EnsureStatus(pmc, Q233GateLegacyQuestId, QuestStatusEnum.Started);
            EnsureStatus(pmc, Q233GateType2QuestId, QuestStatusEnum.Started);

            // ===== v2.7.0：q233 开启判定（q232 完成即可，不再要求预先持有血清）=====
            // q232 完成 → 幂等置 AvailableForStart；q232 未完成且 q233 尚未完成 → 清理旧档残留的
            // AvailableForStart/Started 状态，避免未完成 q232 也能接取。已 Success 的 q233 不动。
            bool q232Success = StatusOf(pmc, Quest232Id) == QuestStatusEnum.Success;
            QuestStatus? q233Status = pmc.Quests?.FirstOrDefault(q => (string)q.QId == Quest233Id);
            if (q233Status == null || q233Status.Status != QuestStatusEnum.Success)
            {
                if (q232Success)
                {
                    EnsureStatus(pmc, Quest233Id, QuestStatusEnum.AvailableForStart);
                }
                else if (q233Status != null)
                {
                    pmc.Quests!.Remove(q233Status);
                }
            }
            // q226/q227（Skier 击杀与恶果）暂时下线，收敛层同步移除其 Skier 锁定逻辑

            // ===== v2.6.0：章节一 8 阶段 + 结局收敛 =====
            // q249（反抗无名者线）完成 → Chapter1End=1；q248「留在船上」由对话 setVars 直接置 1。
            if (StatusOf(pmc, Quest249Id) == QuestStatusEnum.Success)
            {
                pmc.Variables ??= new Dictionary<MongoId, int>();
                pmc.Variables[new MongoId(Chapter1EndVar)] = 1;
            }

            // 章节一 阶段7/8 与 章节二 阶段5/6 笔记
            if (StatusOf(pmc, Stage7Id) >= QuestStatusEnum.Started) MarkNote(pmc, ChapterNote7Id);
            if (StatusOf(pmc, Stage8Id) >= QuestStatusEnum.Started) MarkNote(pmc, ChapterNote8Id);
            if (StatusOf(pmc, Chapter2Stage5Id) >= QuestStatusEnum.Started) MarkNote(pmc, Chapter2Note5Id);
            if (StatusOf(pmc, Chapter2Stage6Id) >= QuestStatusEnum.Started) MarkNote(pmc, Chapter2Note6Id);
            // 12.24：章节二阶段7（救出骑士 = Aster q37 完成）+ 笔记7
            if (StatusOf(pmc, Chapter2Stage7Id) >= QuestStatusEnum.Started) MarkNote(pmc, Chapter2Note7Id);

            // 章节一容器 Success = 阶段8（末阶段）Success；章节二容器 Success = 阶段7（末阶段）Success
            if (StatusOf(pmc, Stage8Id) >= QuestStatusEnum.Success)
            {
                EnsureStatus(pmc, ChapterId, QuestStatusEnum.Success);
                MarkNote(pmc, ChapterEndNote1Id);
            }
            if (StatusOf(pmc, Chapter2Stage7Id) >= QuestStatusEnum.Success)
            {
                EnsureStatus(pmc, Chapter2Id, QuestStatusEnum.Success);
                MarkNote(pmc, ChapterEndNote2Id);
            }

            // 12.27：服务端主动写入成就，避免客户端藏身处解锁后未结束战局就重启/转生导致丢失
            if (StatusOf(pmc, AsterQuest40Id) == QuestStatusEnum.Success)
            {
                LeafTraderLoad.WriteAchievementToProfile(pmc, LeafTraderLoad.AchInheritorId, "继承者");
            }
            if (StatusOf(pmc, AsterQuest263Id) == QuestStatusEnum.Success)
            {
                LeafTraderLoad.WriteAchievementToProfile(pmc, LeafTraderLoad.AchSeductiveId, "靡靡之音");
            }
            if (StatusOf(pmc, Quest261SeaId) == QuestStatusEnum.Success)
            {
                LeafTraderLoad.WriteAchievementToProfile(pmc, LeafTraderLoad.AchSeaSongId, "沫染尘");
            }

            // 12.27 成就「火种」「繁花雨」改为对应任务 Success 奖励原生发放；这里保留旧档兼容补写
            // Leaf.txt：火种只看 q264 般若完成；繁花雨只看 Aster q262 繁花雨 或 q260 沫染尘 完成
            if (StatusOf(pmc, Quest264Id) == QuestStatusEnum.Success)
            {
                EnsureStatus(pmc, AchFireTriggerQuestId, QuestStatusEnum.Success);
                LeafTraderLoad.WriteAchievementToProfile(pmc, LeafTraderLoad.AchFireId, "火种");
            }
            if (StatusOf(pmc, AsterQuest262Id) == QuestStatusEnum.Success
                || StatusOf(pmc, AsterQuest260Id) == QuestStatusEnum.Success)
            {
                EnsureStatus(pmc, AchFlowerRainTriggerQuestId, QuestStatusEnum.Success);
                LeafTraderLoad.WriteAchievementToProfile(pmc, LeafTraderLoad.AchFlowerRainId, "繁花雨");
            }

            // 12.27：用 Leaf 已记录的成就供货发放单补齐历史丢失的自定义成就（如转生前未战局上报的繁花雨）
            LeafAchievementSupply.SyncAwardedAchievements(pmc, knownSessionId);

            // 12.26 成就「渊海歌」桥接任务：
            // 只构建在服务端——五个前置成就全部写入 pmc.Achievements（转生保留）后直接置 Success；
            // 未收齐时强制回到 Started，修复旧版客户端 InstantComplete 误完成的状态。
            bool deepSeaAllDone = pmc.Achievements != null;
            if (deepSeaAllDone)
            {
                foreach (string achId in LeafTraderLoad.DeepSeaRequiredAchievementIds)
                {
                    if (!pmc.Achievements!.ContainsKey(new MongoId(achId)))
                    {
                        deepSeaAllDone = false;
                        break;
                    }
                }
            }
            if (deepSeaAllDone)
            {
                SetStatusExact(pmc, LeafTraderLoad.AchDeepSeaBridgeQuestId, QuestStatusEnum.Success);
                LeafTraderLoad.WriteAchievementToProfile(pmc, LeafTraderLoad.AchDeepSeaId, "渊海歌");
            }
            else
            {
                SetStatusExact(pmc, LeafTraderLoad.AchDeepSeaBridgeQuestId, QuestStatusEnum.Started);
            }

            // ===== 12.24：分支落定变量 + 缺省变量补 0（供 Aster 的 q250~q253 / q38 互斥判定读取）=====
            // f0b0: 0=无 Leaf 节点（q246 未决且未完成 q249）/ 1=q249 完成（旧档口径）/ 2=q246 原地 / 3=q248 下船
            pmc.Variables ??= new Dictionary<MongoId, int>();
            int f093Val = 0;
            pmc.Variables.TryGetValue(new MongoId(FlagFinalPathVar), out f093Val);
            int leafBranch = 0;
            if (f093Val == 1) leafBranch = 2;
            else if (f093Val == 2) leafBranch = 3;
            else if (StatusOf(pmc, Quest249Id) == QuestStatusEnum.Success) leafBranch = 1;
            pmc.Variables[new MongoId(FlagLeafBranchVar)] = leafBranch;
            if (!pmc.Variables.ContainsKey(new MongoId(FlagSerumLegacyVar))) pmc.Variables[new MongoId(FlagSerumLegacyVar)] = 0;
            if (!pmc.Variables.ContainsKey(new MongoId(FlagOathVar))) pmc.Variables[new MongoId(FlagOathVar)] = 0;

            // 12.24：q261 渊海歌 —— 完成 Aster q260 沫染尘 后开启（跨 mod 任务状态引用）
            if (StatusOf(pmc, AsterQuest260Id) == QuestStatusEnum.Success)
            {
                EnsureStatus(pmc, Quest261SeaId, QuestStatusEnum.AvailableForStart);
            }

            // 成就 → 供货注入：以上收敛可能刚把 q40/q263/火种触发任务置为 Success，这里立即核对发放
            LeafAchievementSupply.ReconcilePmc(pmc, knownSessionId);
        }
        catch (Exception e)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] ConvergeQuestState error: " + e.Message);
        }
    }

    internal static QuestStatusEnum StatusOf(PmcData pmc, string id)
    {
        if (pmc.Quests == null)
        {
            return QuestStatusEnum.Locked;
        }
        foreach (QuestStatus q in pmc.Quests)
        {
            if ((string)q.QId == id)
            {
                return q.Status;
            }
        }
        return QuestStatusEnum.Locked;
    }

    /// <summary>
    /// 拾取即时落库：客户端拿到字条会调 /client/completable-item/quests/list，服务端只把命中的
    /// AutoStart=CompletableItem 任务标成 Started 塞进响应，**不写档案**；档案记录要等下一次
    /// quest/list 才由 StartStorylineQuest 补建。于是同一个任务被“宣告”两次：一次拾取响应，
    /// 一次列表里作为新任务出现 —— 后者就是章节开启横幅的第二次弹出（只第二次，之后记录稳定）。
    /// 这里在拾取响应之后、按同样的条件把档案记录补上（Started + 正确 StartTime），让下一次列表不再“新出现”。
    /// 只处理 Leaf 自己的 id，不碰原生任务。
    /// </summary>
    internal static void PersistCompletableItemStart(MongoId sessionId, string itemTpl)
    {
        PmcData? pmc = LeafTraderLoad.ProfileHelper?.GetPmcProfile(sessionId);
        TemplateTable? tt = LeafTraderLoad.TemplateTable;
        if (pmc == null || tt?.Quests == null || string.IsNullOrEmpty(itemTpl))
        {
            return;
        }
        try
        {
            int started = 0;
            foreach (KeyValuePair<MongoId, Quest> kv in tt.Quests)
            {
                string id = (string)kv.Key;
                if (!id.StartsWith(LeafIdPrefix))
                {
                    continue;
                }
                List<QuestCondition>? auto = kv.Value?.Conditions?.AutoStart;
                if (auto == null || auto.Count == 0)
                {
                    continue;
                }
                bool hit = false;
                foreach (QuestCondition c in auto)
                {
                    if (c.ConditionType == "CompletableItem" && c.Target?.Item == itemTpl)
                    {
                        hit = true;
                        break;
                    }
                }
                if (!hit)
                {
                    continue;
                }
                if (StatusOf(pmc, id) > QuestStatusEnum.AvailableForStart)
                {
                    continue;
                }
                EnsureStatus(pmc, id, QuestStatusEnum.Started);
                started++;
            }
            if (started > 0)
            {
                LeafTraderLoad.Logger?.Info("[Leaf] 拾取即落库 auto-start 任务 " + started + " 条 (物品 " + itemTpl + ")");
            }
        }
        catch (Exception e)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] PersistCompletableItemStart error: " + e.Message);
        }
    }

    /// <summary>幂等把任务推进到目标状态：不存在则新建；只提升不回退（与 Aster EnsureStatus 逐行一致）</summary>
    private static void EnsureStatus(PmcData pmc, string id, QuestStatusEnum target)
    {
        pmc.Quests ??= new List<QuestStatus>();

        QuestStatus? existing = null;
        foreach (QuestStatus q in pmc.Quests)
        {
            if ((string)q.QId == id)
            {
                existing = q;
                break;
            }
        }

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (existing == null)
        {
            pmc.Quests.Add(new QuestStatus
            {
                QId = new MongoId(id),
                StartTime = ts,
                Status = target,
                StatusTimers = new Dictionary<QuestStatusEnum, double>
                {
                    [QuestStatusEnum.Started] = ts
                }
            });
            return;
        }

        if (existing.Status != QuestStatusEnum.Success && existing.Status < target)
        {
            existing.Status = target;
            existing.StatusTimers ??= new Dictionary<QuestStatusEnum, double>();
            existing.StatusTimers[target] = ts;
        }

        // 原生自动开始（AutoStart）路径建记录时 startTime 写 0、只在 StatusTimers 里记 Started 时刻。
        // 客户端会把"Started 但 startTime=0"的章节容器误判为章节新开始，任务列表/状态刷新时重复弹章节横幅。
        // 这里回填为真实 Started 时间戳（无 timers 才退当前时刻），对齐原生正常记录。
        if (existing.StartTime <= 0)
        {
            long started = ts;
            if (existing.StatusTimers != null
                && existing.StatusTimers.TryGetValue(QuestStatusEnum.Started, out double st) && st > 0)
                started = (long)st;
            existing.StartTime = started;
        }
    }

    /// <summary>把任务状态精确置为目标值（可回退），仅用于服务端完全接管的隐藏桥接任务。</summary>
    private static void SetStatusExact(PmcData pmc, string id, QuestStatusEnum target)
    {
        pmc.Quests ??= new List<QuestStatus>();
        QuestStatus? existing = null;
        foreach (QuestStatus q in pmc.Quests)
        {
            if ((string)q.QId == id)
            {
                existing = q;
                break;
            }
        }

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (existing == null)
        {
            pmc.Quests.Add(new QuestStatus
            {
                QId = new MongoId(id),
                StartTime = ts,
                Status = target,
                StatusTimers = new Dictionary<QuestStatusEnum, double>
                {
                    [QuestStatusEnum.Started] = ts
                }
            });
            return;
        }

        if (existing.Status != target)
        {
            existing.Status = target;
            existing.StatusTimers ??= new Dictionary<QuestStatusEnum, double>();
            if (target == QuestStatusEnum.Started)
            {
                existing.StatusTimers.Remove(QuestStatusEnum.Success);
                if (!existing.StatusTimers.TryGetValue(QuestStatusEnum.Started, out double startedAt) || startedAt <= 0)
                {
                    existing.StatusTimers[QuestStatusEnum.Started] = existing.StartTime > 0 ? existing.StartTime : ts;
                }
            }
            else
            {
                existing.StatusTimers[target] = ts;
            }
        }

        if (existing.StartTime <= 0)
        {
            long started = ts;
            if (existing.StatusTimers != null
                && existing.StatusTimers.TryGetValue(QuestStatusEnum.Started, out double st) && st > 0)
            {
                started = (long)st;
            }
            existing.StartTime = started;
        }
    }

    private static int GetVar(PmcData pmc, string id)
    {
        if (pmc.Variables != null && pmc.Variables.TryGetValue(new MongoId(id), out int value))
        {
            return value;
        }
        return 0;
    }

    /// <summary>
    /// v2.6.5：玩家完成章节二阶段2（在灯塔拿到改造过的对讲机）后，
    /// 由 Lantern 通过原版 MailSendService 向玩家消息栏发送一条「······」。
    /// 使用 Profile 变量 f0b6 保证只发一次；旧存档若阶段2已完成，下次任务列表收敛时补发。
    /// </summary>
    private static void EnsureLanternRadioMessage(PmcData pmc)
    {
        try
        {
            if (StatusOf(pmc, Chapter2Stage2Id) < QuestStatusEnum.Success
                || GetVar(pmc, FlagLanternMessageVar) == 1)
            {
                return;
            }
            if (!pmc.SessionId.HasValue)
            {
                return;
            }
            MailSendService? mailSend = LeafTraderLoad.MailSendService;
            if (mailSend == null)
            {
                LeafTraderLoad.Logger?.Warning("[Leaf] Lantern 消息未发送：MailSendService 不可用");
                return;
            }

            mailSend.SendDirectNpcMessageToPlayer(
                pmc.SessionId.Value,
                LeafTraderLoad.LanternTraderId,
                MessageType.NpcTraderMessage,
                "······",
                null);

            pmc.Variables ??= new Dictionary<MongoId, int>();
            pmc.Variables[new MongoId(FlagLanternMessageVar)] = 1;
            LeafTraderLoad.Logger?.Info("[Leaf] Lantern 消息已发送（章节二阶段2完成，玩家消息栏）");
        }
        catch (Exception e)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] EnsureLanternRadioMessage error: " + e.Message);
        }
    }

    /// <summary>点亮章节笔记（value=true 才会在章节详情页显示，Aster 同款）。
    /// 2026-12-27：新点亮的笔记还要走原版通知通道——把 noteId 追加进 EventOutputHolder 当前响应缓存的
    /// NewQuestNotes（原版 QuestRewardHelper.AddQuestNote 同款做法），客户端才会当场刷新章节详情页；
    /// 否则只写了服务端存档，客户端本地 QuestNotes 不更新，要等整份 profile 重下发（登录/战后）才显示。</summary>
    private static void MarkNote(PmcData pmc, string noteId)
    {
        pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
        MongoId id = new MongoId(noteId);
        bool alreadyLit = pmc.QuestNotes.TryGetValue(id, out bool old) && old;
        pmc.QuestNotes[id] = true;
        if (!alreadyLit) NotifyNewQuestNote(pmc, id);
    }

    /// <summary>把新点亮的 noteId 追加进当前 session 的 ItemEventRouterResponse.ProfileChanges[session].NewQuestNotes。
    /// item-event 处理期间（如 QuestHelper.UpdateQuestState 后缀）→ 随当次响应下发；
    /// 其它时机（如 QuestCallbacks.ListQuests 前缀）→ 留在缓存 output 里，随下一次 item-event 响应下发
    /// （EventOutputHolder 只在 ItemEventCallbacks.HandleEvents 的 finally 里 ResetOutput）。</summary>
    private static void NotifyNewQuestNote(PmcData pmc, MongoId noteId)
    {
        try
        {
            if (LeafTraderLoad.EventOutputs == null || pmc.SessionId == null) return;
            MongoId sessionId = pmc.SessionId.Value;
            if (sessionId.IsEmpty) return;
            SPTarkov.Server.Core.Models.Eft.ItemEvent.ItemEventRouterResponse? output = LeafTraderLoad.EventOutputs.GetOutput(sessionId);
            if (output?.ProfileChanges == null) return;
            if (!output.ProfileChanges.TryGetValue(sessionId, out var change) || change == null) return;
            change.NewQuestNotes ??= new List<MongoId>();
            if (!change.NewQuestNotes.Contains(noteId)) change.NewQuestNotes.Add(noteId);
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] NotifyNewQuestNote error: " + ex.Message);
        }
    }

    /// <summary>解锁 Leaf 商人：Unlocked=true（商店可进）+ DialogueAvailable=true（可进入对话），只提升不回退</summary>
    private static void EnsureTraderUnlocked(PmcData pmc)
    {
        pmc.TradersInfo ??= new Dictionary<MongoId, TraderInfo>();
        MongoId id = new MongoId(TraderId);
        if (!pmc.TradersInfo.TryGetValue(id, out TraderInfo? info) || info == null)
        {
            info = new TraderInfo
            {
                LoyaltyLevel = 1,
                SalesSum = 0,
                Standing = 0.2
            };
            pmc.TradersInfo[id] = info;
        }
        info.Unlocked = true;
        info.Disabled = false;
        info.DialogueAvailable = true;
    }

    private static bool HasNote(PmcData pmc, string tpl)
    {
        try
        {
            return pmc.Inventory?.Items != null && pmc.Inventory.Items.Any(i => (string)i.Template == tpl);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// /client/quest/list 前缀：路由处理器经 HttpRouter 委托调用，不会被 JIT 内联（Aster v3.6.0 踩过 QuestController.GetClientQuests 被内联的坑）。
/// </summary>
public class LeafQuestListSyncPatch : AbstractPatch
{
    public LeafQuestListSyncPatch() : base("leaf.story.notes.callback")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(QuestCallbacks).GetMethod("ListQuests", new[]
        {
            typeof(string),
            typeof(ListQuestsRequestData),
            typeof(MongoId)
        });
    }

    [PatchPrefix]
    private static void Prefix(string url, ListQuestsRequestData info, MongoId sessionID)
    {
        LeafQuestSync.Converge(sessionID);
    }
}

public class LeafQuestStateSyncPatch : AbstractPatch
{
    public LeafQuestStateSyncPatch() : base("leaf.story.statechange")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(QuestHelper).GetMethod("UpdateQuestState",
            BindingFlags.Instance | BindingFlags.NonPublic, null, new[]
            {
                typeof(PmcData),
                typeof(QuestStatusEnum),
                typeof(MongoId)
            }, null);
    }

    [PatchPostfix]
    private static void Postfix(PmcData pmcData, QuestStatusEnum newQuestState, MongoId questId)
    {
        LeafQuestSync.Converge(pmcData);
    }
}

/// <summary>
/// /client/completable-item/quests/list 后缀：客户端拾取字条时由服务端“宣告”哪些任务自动开始，
/// 但原生只改响应不写档案，下一次 quest/list 才补建记录，导致同一章节被宣告两次（第二次就是重弹的章节横幅）。
/// 在响应之后立刻把档案记录补上，使后续列表不再把它当成新任务。
/// </summary>
public class LeafCompletableItemStartPatch : AbstractPatch
{
    public LeafCompletableItemStartPatch() : base("leaf.completableitem.start")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(QuestCallbacks).GetMethod("GetCompletableItemQuests", new[]
        {
            typeof(string),
            typeof(CompletableItemQuestsRequest),
            typeof(MongoId)
        });
    }

    [PatchPostfix]
    private static void Postfix(string url, CompletableItemQuestsRequest info, MongoId sessionID)
    {
        LeafQuestSync.PersistCompletableItemStart(sessionID, (string)info.CompletableItemId);
    }
}
