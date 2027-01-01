using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Eft.Hideout;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Enums.Hideout;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils.Json;
using IoPath = System.IO.Path;

namespace LeafTrader;

/// <summary>
/// Leaf 任务链（章节「暮生羽蝶，破碎流火」+ 211~221）。
/// 机制一律照 Aster：CustomQuestService.CreateQuest + QuestLocales / MainQuestNotes / QuestSettings.Chapters、
/// 任务物品 CreateItemFromClone（Notes 父类）+ 实验室内固定刷点、击杀/上交/撤离计数条件、经验/信赖/物品/技能奖励。
/// 全部文本来自 Leaf.txt（Aster权威文档2.0\Leaf\Leaf.txt），未写的部分一律用单个空格。
/// </summary>
public partial class LeafTraderLoad
{
    // ==================== id 段（65a + 17 个 0 + f + 3 位 hex，与 Aster/Leaf 现有 id 完全不重叠）====================
    private const string LeafIdPrefix = "65a00000000000000000f";

    /// <summary>章节容器「暮生羽蝶，破碎流火」</summary>
    private const string ChapterQuestId = LeafIdPrefix + "000";

    private const string Stage1QuestId = LeafIdPrefix + "002";
    // 原生 BEAR 链 68d96e13 同款 hidden Discover 注册环：AFF=FindItem(字条)+CompletableItem(字条)
    private const string LeafNoteRegisterQuestId = LeafIdPrefix + "011";
    // 原生 Batya 同款的“读物品标记任务”（68d6894a05ab6c954c01f65e 同构）：完成时把字条写入 pmc.CompletableItems
    private const string LeafNoteMarkerQuestId = LeafIdPrefix + "001";
    private const string Stage2QuestId = LeafIdPrefix + "003";
    private const string Stage3QuestId = LeafIdPrefix + "004";
    private const string Stage4QuestId = LeafIdPrefix + "005";
    private const string Quest211Id = LeafIdPrefix + "006"; // 沉默之人
    private const string Quest212Id = LeafIdPrefix + "007"; // Raider
    private const string Quest213Id = LeafIdPrefix + "008"; // Scav
    private const string Quest214Id = LeafIdPrefix + "009"; // Usec
    private const string Quest215Id = LeafIdPrefix + "00a"; // Black Division
    private const string Quest216Id = LeafIdPrefix + "00b"; // 疑问
    private const string Quest217Id = LeafIdPrefix + "00c"; // Sanitar
    private const string Quest218Id = LeafIdPrefix + "00d"; // Glukhar
    private const string Quest219Id = LeafIdPrefix + "00e"; // Shturman
    private const string Quest220Id = LeafIdPrefix + "00f"; // Reshala
    private const string Quest221Id = LeafIdPrefix + "010"; // Rouge

    // 章节二「遗弃者们」+ 222（id 段 012~016，与章节一 000~011 不重叠）
    private const string Chapter2QuestId = LeafIdPrefix + "012";
    private const string LeafNote2RegisterQuestId = LeafIdPrefix + "013";
    private const string LeafNote2MarkerQuestId = LeafIdPrefix + "014";
    private const string Chapter2StageQuestId = LeafIdPrefix + "015";
    private const string Quest222Id = LeafIdPrefix + "016";

    /// <summary>任务物品「1号与7号的对话记录」（克隆「来自Voevoda的人质疏散报告」）</summary>
    public const string LeafNoteTpl = LeafIdPrefix + "020";

    /// <summary>任务物品「1号与13号的对话记录」（同基底材质，工厂刷点）</summary>
    public const string LeafNote2Tpl = LeafIdPrefix + "021";

    /// <summary>q224 任务物品「1号与7号的对话记录2」（森林刷点，Voevoda 报告基底）</summary>
    public const string LeafRecord2Tpl = LeafIdPrefix + "02b";

    // ==================== 伊森线普通剧情物品（不挂任务，地图默认刷新，死亡不掉落） ====================

    /// <summary>「47号实验体交接记录」（更新企业协作流程的文件指示基底，实验室）</summary>
    public const string LeafHandoverTpl = LeafIdPrefix + "022";
    /// <summary>「实验员伊森写下的字条」（USEC 尸体笔记基底，实验室）</summary>
    public const string LeafEthanNoteTpl = LeafIdPrefix + "023";
    /// <summary>「泰拉员工留下的纸条」（岗亭便条基底，实验室）</summary>
    public const string LeafTerraNoteTpl = LeafIdPrefix + "024";
    /// <summary>「一张字条」伊森最后字条（受害者笔记基底，街区）</summary>
    public const string LeafEthanLastNoteTpl = LeafIdPrefix + "025";

    // 五件信物（TG-Vi-24 原型疫苗基底，无字条正文，简介=各自名称）
    public const string LeafRelicEyeTpl = LeafIdPrefix + "026";   // 阿耳格斯之眼（灯塔）
    public const string LeafRelicHeartTpl = LeafIdPrefix + "027"; // 史尔特尔之心（海岸线）
    public const string LeafRelicTearTpl = LeafIdPrefix + "028";  // 提坦尼亚之泪（破冰船）
    public const string LeafRelicScaleTpl = LeafIdPrefix + "029"; // 耶梦加得之鳞（中心区）
    public const string LeafRelicHornTpl = LeafIdPrefix + "02a";  // 弥诺陶洛斯之角（迷宫）

    /// <summary>
    /// 伊森线纯收集/剧情物（原生证据笔记档，对齐 The Ticket 小罪证模板）：
    /// QuestItem=false，作为普通强制战利品默认刷新，不挂活动 FindItem、不在动态地图标位置；
    /// 拾取后进入任务物品栏（信物由任务栏路由补丁兜底），死亡不掉落。
    /// </summary>
    internal static readonly HashSet<MongoId> RelicOnlyIds = new()
    {
        new MongoId(LeafRelicEyeTpl),
        new MongoId(LeafRelicHeartTpl),
        new MongoId(LeafRelicTearTpl),
        new MongoId(LeafRelicScaleTpl),
        new MongoId(LeafRelicHornTpl),
    };

    internal static readonly HashSet<MongoId> EthanCollectibleIds = new()
    {
        new MongoId(LeafHandoverTpl),
        new MongoId(LeafEthanNoteTpl),
        new MongoId(LeafTerraNoteTpl),
        new MongoId(LeafEthanLastNoteTpl),
        new MongoId(LeafRelicEyeTpl),
        new MongoId(LeafRelicHeartTpl),
        new MongoId(LeafRelicTearTpl),
        new MongoId(LeafRelicScaleTpl),
        new MongoId(LeafRelicHornTpl),
        // v2.3.0：Lantern 字条 + 两剂血清同信物档（QI=false，任务栏路由兜底）
        new MongoId(LanternNoteTpl),
        new MongoId(SerumType2Tpl),
        new MongoId(SerumLegacyTpl),
        // v2.4.7：对讲机退出兜底清单——QI=true 走原生路由后本补丁对它永不命中；
        // 死亡保留仍由 LeafQuestItemKeepPatch.QuestItemTpls 负责（对齐 Aster items_quest 清单）。
    };

    /// <summary>224 找物任务（完成 222 之后开启；森林找到对话记录2）</summary>
    private const string Quest224Id = LeafIdPrefix + "017";

    // ==================== v2.3.0 新任务段（Leaf.txt 12-04 版 223~235）====================
    private const string Quest223Id = LeafIdPrefix + "049"; // 决斗（Leaf 对话，完成224开启）
    private const string Quest225Id = LeafIdPrefix + "04a"; // 逃离（Leaf 对话，好感3级+完成223开启）
    private const string Quest228Id = LeafIdPrefix + "04d"; // Kaban
    private const string Quest229Id = LeafIdPrefix + "04e"; // Kollontay
    private const string Quest230Id = LeafIdPrefix + "04f"; // Knight/Birdeye/BigPipe
    private const string Quest231Id = LeafIdPrefix + "050"; // 邪教徒祭司
    internal const string Quest232Id = LeafIdPrefix + "051"; // 链接（无线电对话任务，Lantern）
    internal const string Quest233Id = LeafIdPrefix + "052"; // 逃离（Leaf 对话，交付血清）
    private const string Quest234Id = LeafIdPrefix + "053"; // 清理（实验室击杀八个任意目标）
    private const string Quest235Id = LeafIdPrefix + "054"; // 海边的回响（Leaf 对话任务）

    // 章节1 阶段5/阶段6（f055/f056）与章节2 阶段2/3/4（f057/f058/f059）
    private const string Stage5QuestId = LeafIdPrefix + "055";
    private const string Stage6QuestId = LeafIdPrefix + "056";
    private const string Chapter2Stage2QuestId = LeafIdPrefix + "057";
    private const string Chapter2Stage3QuestId = LeafIdPrefix + "058";
    internal const string Chapter2Stage4QuestId = LeafIdPrefix + "059";

    // v2.3.0 新物品：Lantern 字条（灯塔）/ 2型血清（中心区，q232 后刷新）/ 破碎者的遗产（医疗站配方产物）
    public const string LanternNoteTpl = LeafIdPrefix + "02c";
    public const string SerumType2Tpl = LeafIdPrefix + "02d";
    public const string SerumLegacyTpl = LeafIdPrefix + "02e";
    // v2.4.0：改造过的对讲机（Tetriz 基底，字条旁刷点；Leaf.txt 12-05 版 277 行——无线电方案弃用后的剧情信物）
    public const string LanternRadioTpl = LeafIdPrefix + "02f";
    private const string LanternRadioBaseTpl = "5c12620d86f7743f8b198b72"; // Tetriz 便携式游戏机

    // 章节笔记（MainQuestNotes）：每阶段一条 Started 笔记
    private const string ChapterNote1Id = LeafIdPrefix + "030";
    private const string ChapterNote2Id = LeafIdPrefix + "031";
    private const string ChapterNote3Id = LeafIdPrefix + "032";
    private const string ChapterNote4Id = LeafIdPrefix + "033";
    private const string Chapter2Note1Id = LeafIdPrefix + "034";
    // v2.3.0 新阶段笔记：章节1 阶段5/6（f035/f036），章节2 阶段2/3/4（f037/f038/f039）
    private const string ChapterNote5Id = LeafIdPrefix + "035";
    private const string ChapterNote6Id = LeafIdPrefix + "036";
    private const string Chapter2Note2Id = LeafIdPrefix + "037";
    private const string Chapter2Note3Id = LeafIdPrefix + "038";
    private const string Chapter2Note4Id = LeafIdPrefix + "039";
    // 章节完成笔记（Success 笔记，和 Started 笔记分开注册）
    private const string ChapterEndNote1Id = LeafIdPrefix + "07e";
    private const string ChapterEndNote2Id = LeafIdPrefix + "07f";

    // 对话任务完成变量（Profile 变量，对话里 SetVariable 置 1，任务 AFF 读它）
    private const string Quest211DoneVar = LeafIdPrefix + "040";
    private const string Quest216DoneVar = LeafIdPrefix + "041";

    // v2.3.0 对话任务完成变量（223/225/232/233/235 + 两处保留占位阶段）
    private const string Quest223DoneVar = LeafIdPrefix + "045";
    private const string Quest225DoneVar = LeafIdPrefix + "046";
    private const string Quest232DoneVar = LeafIdPrefix + "047";
    private const string Quest233DoneVar = LeafIdPrefix + "048";
    private const string Quest235DoneVar = LeafIdPrefix + "05a";
    // v2.3.1 q233 前置标记（Profile 变量，收敛层在持有任一血清时置 1，AFS 的 GlobalVariableValue 条件读取；
    // 原生 GlobalVariableRequirementsMet 只认 AFS 里的 GlobalVariableValue/CompletableItem，FindItem 不参与 AFS 判定）
    internal const string SerumFoundVar = LeafIdPrefix + "1e1";
    // v2.3.2 q233 血清门控任务（隐身，NotDisplayed，收敛层恒置 Started）：不参与任何完成链，
    // 只承载一条单目标 AFF 交付条件，供 q233 对话选项的 HasItemForHandover 按物品精确门控——
    // 原版 678fa2fe/69c2a3c0/69c151fd 多条件交付对话同款机制（每个选项引用自己的条件，客户端按库存实时评估）。
    internal const string Q233GateLegacyQuestId = LeafIdPrefix + "1e2"; // 门控·破碎者的遗产
    internal const string Q233GateType2QuestId = LeafIdPrefix + "1e3"; // 门控·2型血清
    internal const string Q233GateLegacyCondId = LeafIdPrefix + "1e4"; // 遗产 AFF 交付条件 id
    internal const string Q233GateType2CondId = LeafIdPrefix + "1e5"; // 2型 AFF 交付条件 id
    // q233 对话选项可见性标记（Profile 变量，收敛层按当前库存每次写 1/0，对话选项 needVar 读取）：
    // q233 改为 q232 完成即开启，无血清时只显示“离开”；拿到哪种血清就只出现对应交付选项。
    internal const string SerumLegacyHeldVar = LeafIdPrefix + "1e6";
    internal const string SerumType2HeldVar = LeafIdPrefix + "1e7";
    // 章节1 阶段6 占位变量（文档未给完成条件：和Leaf一起度过在海边小屋的生活）
    private const string Stage6PlaceholderVar = LeafIdPrefix + "05b";
    // 章节2 阶段4 占位变量（文档未给完成条件：暂时放弃寻找遗弃者们留下的踪迹）
    private const string Chapter2Stage4PlaceholderVar = LeafIdPrefix + "05c";

    // 条件 / 奖励 id 计数段（f1e1~f1e5 为旧版隐身门控任务/条件占用；f200~f2ff 为奖励段）
    private int _leafCondCounter = 0x100;
    private int _leafRewardCounter = 0x200;

    private string LeafCondId()
    {
        if (_leafCondCounter == 0x1E1)
        {
            _leafCondCounter = 0x300; // 跳过 f1e1~f1e5 与 f200~f2ff 奖励段
        }
        if (_leafCondCounter > 0x3FF)
        {
            throw new InvalidOperationException("[Leaf] 任务条件 id 段（f100~f1e0 / f300~f3ff）用尽");
        }
        return LeafIdPrefix + (_leafCondCounter++).ToString("x3");
    }

    private string LeafRewardId()
    {
        if (_leafRewardCounter > 0x2FF)
        {
            throw new InvalidOperationException("[Leaf] 任务奖励 id 段（f200~f2ff）用尽");
        }
        return LeafIdPrefix + (_leafRewardCounter++).ToString("x3");
    }

    // ==================== 常量 ====================
    private const string ChapterName = "暮生羽蝶，破碎流火";
    private const string Chapter2Name = "遗弃者们";
    private const string LeafQuestImage = "/files/quest/icon/default.jpg";
    private const string LeafQuestImage234 = "/files/quest/icon/leaf/q234";
    private const string LeafQuestImage236 = "/files/quest/icon/leaf/q236";
    private const string LeafQuestImage245 = "/files/quest/icon/leaf/q245";
    private const string LeafQuestImage247 = "/files/quest/icon/leaf/q247";
    private const string LeafQuestImage249 = "/files/quest/icon/leaf/q249";
    private const string ChapterBannerImage = "/files/quest/icon/leaf/leaf";
    private const string ChapterIconPath = "/files/quest/icon/leaf/chapter_icon_leaf";
    private const string Chapter2BannerImage = "/files/quest/icon/leaf/abandoned_banner";
    private const string Chapter2IconPath = "/files/quest/icon/leaf/abandoned_icon";
    /// <summary>空白占位（文档没写的文本一律用单个空格）</summary>
    private const string Blank = " ";

    private const string NoteBaseTpl = "68d3037c91c2fa84e2044a0d"; // 「来自Voevoda的人质疏散报告」（Notes 可阅读笔记）
    private const string NotesParentId = "67a27459e3515dec4105927b"; // Notes 可阅读笔记父类
    // 其他原生笔记基底（均为 Notes 父类，物品库已核实）
    private const string NoteBaseFileDirectiveTpl = "689b50ec127673bbd40706d1"; // 「更新企业协作流程的文件指示」
    private const string NoteBaseUsecBodyTpl = "6891bb203bbad2a6230f9be8";   // 「USEC 尸体上发现的笔记」
    private const string NoteBaseGuardNoteTpl = "689b51b2987b304021088e93";   // 「岗亭留下的便条」
    private const string NoteBaseVictimTpl = "689b53952b1ac3b0810b7fe0";       // 「受害者的笔记」
    // 信物模型基底：TG-Vi-24 原型疫苗（B.1.2 毒株）——保持原模型，不换磁带预制体
    private const string RelicBaseTpl = "6acc4c757587fb38c508c5fa";
    // 血清/遗产父类：原生任务物品 QuestItem（有可见 FindItem 任务或仅配方产物，QI=true 正常刷新/原生进任务栏）
    // 注意：五件信物不能走 QI=true——客户端只会为活动 FindItem 条件放行 QuestItem 战利品，
    // HandoverItem 不会让物品刷新；信物单独走 RelicWorldParentId + QI=false，原因见 CreateRelicItem。
    private const string RelicParentId = "6a96adbd3d3dd4f0d102a724";
    // 五件信物世界刷点档：TAPES 基底 + QI=false（与旧版已验证可刷新/有任务物品指引的档位一致）；
    // SPT 的 RemoveFoundCompletableItems 清理由 LeafRelicCompletableSkipPatch 豁免。
    private const string RelicWorldParentId = "6516b0f21e733a595c1016fb";
    private const string RubleTpl = "5449016a4bdc2d6f028b456f";

    // 黑色军团狗牌（铁灰 / 绿色 / 红色）
    private static readonly List<string> BdDogtags = new List<string>
    {
        "6a461aed7391ab085a093760",
        "6a461bf82b2264dbe10d0ee6",
        "6a461c41ec88c6b9a509fb17"
    };

    // 击杀条件里的角色 id（与原版任务一致）
    private static readonly List<string> RaiderRoles = new List<string> { "pmcBot" };
    private static readonly List<string> ScavRoles = new List<string> { "assault", "assaultGroup", "savage", "marksman" };
    private static readonly List<string> BlackDivisionRoles = new List<string>
    {
        "pmcBotBlackDiv", "followerBullyBlackDiv", "bossBullyBlackDiv", "blackDivision",
        "bossWedge", "bossWedgeLab", "followerWedgeLab", "pmcBotBlackDivSeason"
    };
    private static readonly List<string> RogueRoles = new List<string>
    {
        "exUsec", "exUsecFree", "followerBigPipe", "followerBirdEye", "bossKnight"
    };

    // v2.3.0 新增击杀目标角色（与原版任务一致）
    private static readonly List<string> BossKabanRoles = new List<string> { "bossBoar" };
    private static readonly List<string> BossKollontayRoles = new List<string> { "bossKolontay" };
    private static readonly List<string> BossKnightRoles = new List<string> { "bossKnight" };
    private static readonly List<string> BossBirdEyeRoles = new List<string> { "followerBirdEye" };
    private static readonly List<string> BossBigPipeRoles = new List<string> { "followerBigPipe" };
    private static readonly List<string> CultistPriestRoles = new List<string> { "sectantPriest" };

    // Lantern 隐藏商人（无线电对话 q232 的发信人；头像用遗弃者们章节图标）
    public const string LanternTraderId = "65a0000000000000000000ec";

    // ==================== 入口 ====================

    /// <summary>任务链总入口：任务物品 → 章节 → 阶段 → 211~224 → 223~235 → 刷点/配方（对话图在 Mod.QuestDialogs.cs）</summary>
    private void CreateLeafQuestContent()
    {
        CreateLeafNoteItem();
        CreateLeafNote2Item();
        CreateLeafRecord2Item();
        CreateLeafHandoverItem();
        CreateLeafEthanNoteItem();
        CreateLeafTerraNoteItem();
        CreateLeafEthanLastNoteItem();
        CreateLeafRelicItems();
        CreateLanternNoteItem();
        CreateLanternRadioItem();   // v2.4.0 对讲机
        CreateSerumItems();
        CreateLeafChapter();
        CreateLeafNoteRegisterQuest();
        CreateLeafNoteMarkerQuest();
        CreateLeafStage1();
        CreateLeafStage2();
        CreateLeafStage3();
        CreateLeafStage4();
        CreateLeafStage5();
        CreateLeafStage6();
        CreateLeafQuest211();
        CreateLeafKillQuests();
        CreateLeafQuest216();
        CreateLeafHuntQuests();
        CreateLeafChapter2();
        CreateLeafNote2RegisterQuest();
        CreateLeafNote2MarkerQuest();
        CreateLeafChapter2Stage();
        CreateLeafChapter2Stage2();
        CreateLeafChapter2Stage3();
        CreateLeafChapter2Stage4();
        CreateLeafQuest222();
        CreateLeafQuest224();
        CreateLeafQuests223To235();
        CreateLeafContent1217();   // 12.17 增量：q235.5~q249 + 阶段7/8 + 章节二阶段5/6 + 新任务物品
        CreateLeafAchievementAmmoItems(); // 成就奖励子弹：骑士（自定义材质 bundle）
        RegisterLeafAchievements();
        InjectLeafNoteSpawn();
        RegisterLegacySerumRecipe();
        RegisterLeafItemsInHandbook();
    }

    // ==================== 任务物品：1号与7号的对话记录 ====================

    /// <summary>文档 94~109 行的字条正文（逐行保留，行间 \n）</summary>
    private const string LeafNoteText =
        "7.14\n" +
        "1：怎么了？\n" +
        "7：我很担心Leaf。\n" +
        "她看起来很虚弱。如果只有那个仪器能保住她的性命，那以后她是不是要一直待在这里了？\n" +
        "1：Leaf比表面看上去要坚强很多，她会没事的。\n" +
        "7：她会死吗？\n" +
        "1：Lantern，我不是医生。\n" +
        "但我知道Leaf不会轻易死在这里，她会活下来的，并且会比你我都活的更久。\n" +
        "7：那我们还要继续前进吗？\n" +
        "1：当然。\n" +
        "但我们可以先在这里停留一段时间，确保Leaf没事了为止，第三实验室也还有很多东西要清理。\n" +
        "7：\n" +
        "7：我不想再失去任何人了。\n" +
        "1：我知道。\n" +
        "所有人都是，Lantern，谁都不想再失去身边的人了。\n" +
        "但我们必须继续前进才行。";

    /// <summary>文档 119~133 行的 13 号字条正文（逐行保留，行间 \n）</summary>
    private const string LeafNote2Text =
        "13：Tagilla怎么样了？\n" +
        "1：暂时冷静下来了。至少可以进行一些简单的交流，我们用药物和他交换了一些东西。\n" +
        "13：他会加入我们吗？\n" +
        "1：不会。能让他暂时冷静下来已经是我们能做到的极限了，我低估了泰拉集团对他造成的影响。\n" +
        "13：我早就告诉过你。\n" +
        "Linna，我以前从来没有见过你这样，这种成功率的事情你之前是绝对不会做的，到底发生什么事了？\n" +
        "1：我认为骑士的处境很危险。\n" +
        "泰拉集结了太多的士兵，多到连那些商人都听到了风声，如果不是因为发现了什么，他们绝对不会这样暴露自己。\n" +
        "13：真的吗？这么多年了，我们连见到骑士一面都无法做到，你真的觉的那群人能找到她？\n" +
        "1：他们曾经做到过一次，很多年以前，而那时候的我们什么都没有阻止，我不能再让那种事情发生了。\n" +
        "13：·····我明白了。\n" +
        "那这些字条，真的不用再烧掉了吗？如果被他们发现了···\n" +
        "1：遗弃者已经藏的够久了。我们的名字总有一天会被他们所知晓。\n" +
        "现在，不妨就由我们来亲口告诉他们。";

    private void CreateLeafNoteItem() => CreateNoteItem(LeafNoteTpl, NoteBaseTpl, "1号与7号的对话记录", "上面记录着两个人用纸笔写下的对话。", LeafNoteText);

    private void CreateLeafNote2Item() => CreateNoteItem(LeafNote2Tpl, NoteBaseTpl, "1号与13号的对话记录", "上面记录着两个人用纸笔写下的对话。", LeafNote2Text);

    /// <summary>q224 任务物：森林「1号与7号的对话记录2」（正文来自 items_quest.json 配置）</summary>
    private void CreateLeafRecord2Item() => CreateNoteItem(LeafRecord2Tpl, NoteBaseTpl, "1号与7号的对话记录2", "上面记录着两个人用纸笔写下的对话。", Blank);

    // 伊森线普通剧情字条：证据档（QI=false），不挂活动任务条件/奖励，地图默认刷新，死亡不掉落
    private void CreateLeafHandoverItem() => CreateNoteItem(LeafHandoverTpl, NoteBaseFileDirectiveTpl, "47号实验体交接记录", "一位实验员写下的交接档案。大概的意思是：47号实验体会因为不同型号的血清注入而变强，但血清的效果同样会反噬她的生命。档案末尾有一段很显然不应该出现在这里的句子，上面提到他要去开会。", Blank, evidence: true);
    private void CreateLeafEthanNoteItem() => CreateNoteItem(LeafEthanNoteTpl, NoteBaseUsecBodyTpl, "实验员伊森写下的字条", "实验员伊森写下的文字，他的情绪相当不稳定，在写完这段文字之后应该去了浴室。", Blank, evidence: true);
    private void CreateLeafTerraNoteItem() => CreateNoteItem(LeafTerraNoteTpl, NoteBaseGuardNoteTpl, "泰拉员工留下的纸条", "一位泰拉员工私下留下的纸条，上面提到他为伊森实验员在街区的Pinewood酒店留下了一间房。", Blank, evidence: true);
    private void CreateLeafEthanLastNoteItem() => CreateNoteItem(LeafEthanLastNoteTpl, NoteBaseVictimTpl, "一张字条", "伊森实验员留下的最后一张字条。", Blank, evidence: true);

    private void CreateNoteItem(string tpl, string baseTpl, string label, string description, string fallbackText, bool evidence = false)
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(baseTpl),
            NewId = new MongoId(tpl),
            ParentId = new MongoId(NotesParentId),
            NewItemName = "item_info_note_leaf_record",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false,
                // 活动任务物：QuestItem=true + QuestStashMaxCount=1；证据收集物：QuestItem=false（普通强制战利品）
                QuestItem = !evidence,
                QuestStashMaxCount = 1.0,
                Personal = evidence,
                NotificationDuration = 0.2f,
                LootExperience = 100,
                DiscardLimit = -1.0
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = LeafItemLocales(tpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = label,
                    ShortName = Blank,
                    Description = description
                }
            })
        }, null);

        if (!result.Success)
        {
            _logger.Error("[Leaf] 任务物品创建失败: " + string.Join("; ", result.Errors));
            return;
        }

        FixLeafClobberedProps(baseTpl, tpl);
        EnforceKeepProps(tpl, evidence);
        AddNotePage(tpl, fallbackText);
        // 登记到死亡保留清单（LeafQuestItemKeepPatch 强制该 tpl 不随死亡/撤离失败被清）
        LeafQuestItemKeepPatch.QuestItemTpls.Add(new MongoId(tpl));
        ItemCreated("[Leaf] 字条已创建: " + tpl + " (" + label + ")");
    }

    /// <summary>五件信物（疫苗基底，无可读字条，简介=各自名称；纯收集品，不挂任务）</summary>
    private void CreateLeafRelicItems()
    {
        CreateRelicItem(LeafRelicEyeTpl, "阿耳格斯之眼");
        CreateRelicItem(LeafRelicHeartTpl, "史尔特尔之心");
        CreateRelicItem(LeafRelicTearTpl, "提坦尼亚之泪");
        CreateRelicItem(LeafRelicScaleTpl, "耶梦加得之鳞");
        CreateRelicItem(LeafRelicHornTpl, "弥诺陶洛斯之角");
    }

    private void CreateRelicItem(string tpl, string name)
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(RelicBaseTpl),
            NewId = new MongoId(tpl),
            ParentId = new MongoId(RelicWorldParentId),
            NewItemName = "item_info_relic_leaf",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false,
                // v2.6.5：五信物改回已验证可刷新的世界档（TAPES 基底 + QI=false + Personal=true）；
                // 隐藏任务仍用 HandoverItem 追踪，DynamicMaps 不显示坐标；死亡保留/任务栏路由/停刷由 Leaf 补丁接管。
                QuestItem = false,
                Personal = true,
                QuestStashMaxCount = 1.0,
                NotificationDuration = 0.2f,
                LootExperience = 100,
                DiscardLimit = -1.0
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = LeafItemLocales(tpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = name,
                    ShortName = name,
                    // 文档 12-04 版：信物简介改为「（名称），伊森实验员留下的遗产之一。」
                    Description = name + "，伊森实验员留下的遗产之一。"
                }
            })
        }, null);

        if (!result.Success)
        {
            _logger.Error("[Leaf] 信物创建失败: " + string.Join("; ", result.Errors));
            return;
        }

        FixLeafClobberedProps(RelicBaseTpl, tpl);
        // v2.6.5：五信物恢复世界档（evidence=true → QI=false/Personal=true），见上方 RelicWorldParentId 注释
        EnforceKeepProps(tpl, true);
        LeafQuestItemKeepPatch.QuestItemTpls.Add(new MongoId(tpl));
        ItemCreated("[Leaf] 信物已创建: " + tpl + " (" + name + ")");
    }

    /// <summary>
    /// v2.3.0 三件新物品（Leaf.txt 12-04 版 233~263 行）：
    /// Lantern留下的字条（岗亭便条基底，灯塔固定刷点）/ 2型血清（疫苗基底，中心区固定刷点）/
    /// 破碎者的遗产（疫苗基底，医疗站配方产物）。死亡不掉落。
    /// v12.27：Lantern留下的字条改为活动任务物档（QI=true、Personal=false），由客户端按“活动任务的目标”放行：
    /// 仅在遗弃者章节阶段2「调查灯塔的海边小屋」开启时显示，不再像证据档那样开局即刷。
    /// </summary>
    private void CreateLanternNoteItem() => CreateNoteItem(
        LanternNoteTpl, NoteBaseGuardNoteTpl, "Lantern留下的字条", "一张Lantern留下的字条，上面写着一些奇怪的内容。", Blank, evidence: false);

    // v2.4.0 改造过的对讲机（Tetriz 基底，纯剧情信物，不挂任务条件；克隆后归 Electronics 分类）
    // v2.4.4：改 QuestItem=true 走原生任务物品链，但 EnforceKeepProps 误传 evidence=true
    // （证据收集档：QI=false + Personal=true），创建后又把 OverrideProperties 覆盖回去——
    // QI 修复从未实际生效，"捡起消失/战后残留"根源一直在。
    // v2.4.7：对齐 Aster 任务物品档（同构参照 = q14 插板三件套：QI/CanSell/Discard）。
    // EnforceKeepProps 改传 evidence=false（活动任务物档，与正常工作的章节字条同款：
    // QI=true、Personal=false），覆盖属性只留三件套 + IsNotDeletable（信物定位：
    // 任务收纳中的对讲机完成后不被客户端清理）。
    private void CreateLanternRadioItem()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(LanternRadioBaseTpl),
            NewId = new MongoId(LanternRadioTpl),
            ParentId = new MongoId("57864a66245977548f04a81f"),
            NewItemName = "item_barter_electr_tetriz_leaf",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false,
                QuestItem = true,
                IsNotDeletableFromQuestStashAfterQuestComplete = true,
                DiscardLimit = -1.0
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = LeafItemLocales(LanternRadioTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "改造过的对讲机",
                    ShortName = Blank,
                    Description = "经过了改造的对讲机，等待Lantern呼叫你吧。"
                }
            })
        }, null);
        if (!result.Success)
        {
            _logger.Error("[Leaf] 对讲机物品创建失败: " + string.Join("; ", result.Errors));
            return;
        }
        // v2.4.7：evidence=false = 活动任务物档（QI=true、Personal=false），对齐 Aster 任务物品档；
        // 此前传 true（证据收集档）会把 OverrideProperties 的 QI=true 覆盖回 false。
        EnforceKeepProps(LanternRadioTpl, false);
        LeafQuestItemKeepPatch.QuestItemTpls.Add(new MongoId(LanternRadioTpl));
        ItemCreated("[Leaf] 对讲机已创建: " + LanternRadioTpl + " (改造过的对讲机)");
    }
    private void CreateSerumItems()
    {
        CreateSerumItem(SerumType2Tpl, "2型血清", "一只血清，或许可以让Leaf的身体恢复到能够正常行动的状态。");
        CreateSerumItem(SerumLegacyTpl, "破碎者的遗产", "伊森实验员留下的产物，它能用来做什么呢？");
    }

    private void CreateSerumItem(string tpl, string name, string description)
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(RelicBaseTpl),
            NewId = new MongoId(tpl),
            ParentId = new MongoId(RelicParentId),
            NewItemName = "item_info_serum_leaf",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false,
                // v2.6.4：2型血清/破碎者的遗产同样改原生任务物品档（父类 QuestItem Node）
                QuestItem = true,
                Personal = false,
                QuestStashMaxCount = 1.0,
                NotificationDuration = 0.2f,
                LootExperience = 100,
                DiscardLimit = -1.0
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = LeafItemLocales(tpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = name,
                    ShortName = name,
                    Description = description
                }
            })
        }, null);

        if (!result.Success)
        {
            _logger.Error("[Leaf] 血清创建失败: " + string.Join("; ", result.Errors));
            return;
        }

        FixLeafClobberedProps(RelicBaseTpl, tpl);
        // v2.6.4：false = 活动任务物档（QI=true、Personal=false、任务栏保留）
        EnforceKeepProps(tpl, false);
        LeafQuestItemKeepPatch.QuestItemTpls.Add(new MongoId(tpl));
        ItemCreated("[Leaf] 血清已创建: " + tpl + " (" + name + ")");
    }

    /// <summary>
    /// 医疗站配方「破碎者的遗产」：医疗站 1 级，投入五件信物各 1，5 秒产出 1 份。
    /// 数据结构照原版 production.json recipes（AreaRequirement + ItemRequirement），直接写入 HideoutTable。
    /// </summary>
    private void RegisterLegacySerumRecipe()
    {
        try
        {
            HideoutProductionData? prod = _hideoutTable?.Production;
            if (prod?.Recipes == null)
            {
                _logger.Warning("[Leaf] hideout production 表不可用，跳过破碎者的遗产配方注册");
                return;
            }
            string recipeId = LeafIdPrefix + "06f";
            if (prod.Recipes.Any(r => r != null && (string)r.Id == recipeId))
            {
                Detail("[Leaf] 破碎者的遗产配方已存在，跳过");
                return;
            }

            List<Requirement> reqs = new List<Requirement>
            {
                new Requirement { AreaType = 7, RequiredLevel = 1, Type = "Area" }
            };
            foreach (string tpl in new[]
                     {
                         LeafRelicEyeTpl, LeafRelicHeartTpl, LeafRelicTearTpl, LeafRelicScaleTpl, LeafRelicHornTpl
                     })
            {
                reqs.Add(new Requirement
                {
                    TemplateId = new MongoId(tpl),
                    Count = 1,
                    IsFunctional = false,
                    IsEncoded = false,
                    IsSpawnedInSession = false,
                    Type = "Item"
                });
            }

            prod.Recipes.Add(new HideoutProduction
            {
                Id = new MongoId(recipeId),
                AreaType = HideoutAreas.MedStation,
                Requirements = reqs,
                ProductionTime = 5.0,
                EndProduct = new MongoId(SerumLegacyTpl),
                NeedFuelForAllProductionTime = false,
                Locked = false,
                Continuous = false,
                Count = 1,
                ProductionLimitCount = 0,
                IsEncoded = false,
                IsCodeProduction = false
            });
            ItemCreated("[Leaf] 配方已注册: 破碎者的遗产 (医疗站1级, 5信物, 5秒)");
        }
        catch (Exception ex)
        {
            _logger.Warning("[Leaf] RegisterLegacySerumRecipe failed: " + ex.Message);
        }
    }

    /// <summary>
    /// 手册条目补登（Aster RegisterAsterItemsInHandbook 同款）：把 items 配置里 addToHandbook=true
    /// 的物品挂进原版手册对应分类，Price=0 只治 handbook node null / 笔记可见，不给货值、不喂跳蚤。
    /// </summary>
    private void RegisterLeafItemsInHandbook()
    {
        try
        {
            var hb = _templateTable.Handbook;
            if (hb?.Items == null)
            {
                _logger.Warning("[Leaf] handbook table unavailable, skip adding Leaf entries");
                return;
            }
            if (_itemConfig?.Items == null || _itemConfig.Items.Count == 0)
            {
                Detail("[Leaf] handbook: 无物品配置，跳过手册注册");
                return;
            }

            // 物品所属分类(_parent) → 该分类在原版手册里挂的 ParentId（按真实类型归类）
            var parentToHbCat = new Dictionary<MongoId, MongoId>();
            foreach (var entry in hb.Items)
            {
                if (entry?.ParentId == null) continue;
                if (!_templateTable.Items.TryGetValue(entry.Id, out var tpl) || tpl?.Parent == null) continue;
                if (!parentToHbCat.ContainsKey(tpl.Parent))
                {
                    parentToHbCat[tpl.Parent] = entry.ParentId;
                }
            }

            int added = 0, already = 0, skipped = 0, recat = 0;
            foreach (var kv in _itemConfig.Items)
            {
                if (kv.Value?.AddToHandbook != true) continue;
                MongoId tplId;
                try { tplId = new MongoId(kv.Key); } catch { continue; }
                if (!_templateTable.Items.TryGetValue(tplId, out var tpl) || tpl?.Parent == null) { skipped++; continue; }

                // 目标手册分类：成就子弹克隆自同父类(Ammo)的原版子弹，不能按 _parent 猜（会被归到第一个出现的口径），
                // 必须直接跟随各自基底子弹在原版手册里的 ParentId（7.62/9x19/12-70/5.56/5.45 各自归档）。
                MongoId? desiredCat = null;
                string? baseTpl = LeafTraderLoad.LeafAchievementAmmoBaseTpl(kv.Key);
                if (!string.IsNullOrEmpty(baseTpl))
                {
                    MongoId baseId = new MongoId(baseTpl);
                    HandbookItem? baseHb = hb.Items.FirstOrDefault(x => x != null && x.Id == baseId);
                    desiredCat = baseHb?.ParentId;
                }
                else if (parentToHbCat.TryGetValue(tpl.Parent, out MongoId mappedCat))
                {
                    desiredCat = mappedCat;
                }

                double hbPrice = Math.Max(0.0, kv.Value?.Price ?? 0.0);
                HandbookItem? existing = hb.Items.FirstOrDefault(x => x != null && x.Id == tplId);
                if (existing != null)
                {
                    // 已有条目（例如 Price=0 的占位）按配置补上真实货值，并修正错误分类
                    if (desiredCat.HasValue && existing.ParentId != desiredCat.Value)
                    {
                        existing.ParentId = desiredCat.Value;
                        recat++;
                    }
                    if (hbPrice > 0 && (existing.Price ?? 0) <= 0)
                    {
                        existing.Price = hbPrice;
                    }
                    already++;
                    continue;
                }
                if (!desiredCat.HasValue) { skipped++; continue; }

                // 默认 Price=0（只补手册节点，不给货值）；配置写了 price 的才带真实货值，
                // Leaf 供货（supply）价格 = 手册价 × buybackPriceMultiplier。
                hb.Items.Add(new HandbookItem
                {
                    Id = tplId,
                    ParentId = desiredCat.Value,
                    Price = hbPrice
                });
                added++;
            }
            Detail("[Leaf] handbook: 按 addToHandbook 注册 added " + added + ", already " + already + ", recat " + recat + ", skipped(无对应分类) " + skipped);
        }
        catch (Exception ex)
        {
            _logger.Warning("[Leaf] RegisterLeafItemsInHandbook failed: " + ex.Message);
        }
    }

    /// <summary>物品文案：中文主档来自 items_quest.json / items_trader.json，非中文来自 data/locales/&lt;lang&gt;.json</summary>
    private Dictionary<string, LocaleDetails> LeafItemLocales(string tpl, Dictionary<string, LocaleDetails> defaults)
    {
        return MergeItemLocalesFromConfig(tpl, defaults);
    }

    /// <summary>克隆会丢掉部分原生属性（重量/尺寸/堆叠），按基底还原</summary>
    private void FixLeafClobberedProps(string sourceTpl, string newTpl)
    {
        if (!_templateTable.Items.TryGetValue(new MongoId(sourceTpl), out var source) || source.Properties == null)
        {
            _logger.Warning("[Leaf] 无法还原物品属性，基底不存在: " + sourceTpl);
            return;
        }
        if (!_templateTable.Items.TryGetValue(new MongoId(newTpl), out var created) || created.Properties == null)
        {
            _logger.Warning("[Leaf] 无法还原物品属性，克隆结果不存在: " + newTpl);
            return;
        }

        TemplateItemProperties src = source.Properties;
        TemplateItemProperties dst = created.Properties;
        // 对齐 Aster FixClobberedProps：克隆会丢掉的值类型逐字段从基底还原（含 StackObjectsCount）
        dst.Weight = src.Weight;
        dst.Width = src.Width;
        dst.Height = src.Height;
        dst.StackMaxSize = src.StackMaxSize;
        dst.StackObjectsCount = src.StackObjectsCount;
        dst.ExaminedByDefault = src.ExaminedByDefault;
        dst.ExamineTime = src.ExamineTime;
        dst.ExamineExperience = src.ExamineExperience;
        dst.LootExperience = src.LootExperience;
        dst.RagFairCommissionModifier = src.RagFairCommissionModifier;
        dst.DiscardLimit = src.DiscardLimit;
        dst.CanSellOnRagfair = src.CanSellOnRagfair;
        dst.BackgroundColor = src.BackgroundColor;
    }

    /// <summary>
    /// 解除克隆基底自带的原版任务绑定，写成可自由拾取的独立保留物品（字条/信物通用）。
    /// evidence=false：活动任务物档（QI=true，对齐原生 BEAR 字条 68dbc04c）；
    /// evidence=true：原生证据收集档（QI=false，对齐 The Ticket 小罪证，普通强制战利品、不标地图）。
    /// </summary>
    private void EnforceKeepProps(string tpl, bool evidence = false)
    {
        if (_templateTable.Items.TryGetValue(new MongoId(tpl), out var item) && item.Properties != null)
        {
            item.Properties.QuestConditions = new List<QuestStatusCondition>();
            item.Properties.CompletableConditions = new List<CompletableCondition>();
            item.Properties.QuestItem = !evidence;
            item.Properties.QuestStashMaxCount = 1.0;
            item.Properties.StackObjectsCount = 1.0;
            item.Properties.Personal = evidence;
            item.Properties.NotificationDuration = 0.2f;
            item.Properties.LootExperience = 100;
            item.Properties.ExamineExperience = 10;
            item.Properties.CanSellOnRagfair = false;
            item.Properties.DiscardLimit = -1.0;
            item.Properties.IsNotDeletableFromQuestStashAfterQuestComplete = !evidence;
            item.Properties.AllowBear = true;
            item.Properties.AllowUsec = true;
            item.Properties.AllowSavage = false;
        }
        else
        {
            _logger.Warning("[Leaf] 无法写任务物品属性: " + tpl);
        }
    }

    /// <summary>字条正文写入本地化表（&lt;tpl&gt;_Note_Page1_Text1）；中文主档来自 items_quest.json 的 notePage1，非中文来自 locales 文件</summary>
    private void AddNotePage(string tpl, string fallbackText)
    {
        string key = tpl + "_Note_Page1_Text1";
        // 2027-01-01 全语言兜底：覆盖 locale 表全部语言；无专属翻译的语言由 LeafNotePageText 回落 en/ch
        foreach (string lang in _localeTable.Global.Keys.ToList())
        {
            if (!_localeTable.Global.TryGetValue(lang, out var lazy) || lazy == null)
            {
                continue;
            }
            // 对齐必须由 TMP 标签控制：原生字条（如 6877c866/6877c2dc）就是用 <align="left"> 左对齐书写，
            // 旧版这里硬编码 center，导致纸面文字全部居中。
            string page = "<align=\"left\"><size=18>" + LeafNotePageText(tpl, lang, fallbackText) + "</size></align>";
            lazy.AddTransformer(dict =>
            {
                if (dict != null)
                {
                    dict[key] = page;
                }
                return dict;
            });
        }
    }

    /// <summary>按语言取字条正文：ch 用 items_quest.json 的 notePage1，其余语言先用 locales 文件，缺则回落中文兜底</summary>
    private string LeafNotePageText(string tpl, string lang, string fallbackText)
    {
        if (lang != "ch")
        {
            // 2027-01-01 全语言兜底：先找本语言文件，其次 en 文件（未支持语言回落英文），最后中文主档
            string? fileText = LeafNotePageFromFile(tpl, lang);
            if (string.IsNullOrEmpty(fileText) && lang != "en")
            {
                fileText = LeafNotePageFromFile(tpl, "en");
            }
            if (!string.IsNullOrEmpty(fileText))
            {
                return fileText!;
            }
        }

        LeafItemLocalesConfig? cfg = null;
        _itemConfig?.Items?.TryGetValue(tpl, out cfg);
        if (!string.IsNullOrEmpty(cfg?.Ch?.NotePage1))
        {
            return cfg!.Ch!.NotePage1!;
        }
        return fallbackText;
    }

    private string? LeafNotePageFromFile(string tpl, string lang)
    {
        if (_localeFiles.TryGetValue(lang, out LeafLocaleFile? f) && f.Items != null
            && f.Items.TryGetValue(tpl, out LeafItemLocaleOverride? o) && !string.IsNullOrEmpty(o?.NotePage1))
        {
            return o!.NotePage1!;
        }
        return null;
    }

    /// <summary>剧情物品刷点：字条/任务物吸附附近原生战利品锚点；五件信物固定坐标刷新（不吸附）</summary>
    private void InjectLeafNoteSpawn()
    {
        // 实验室：1号与7号对话记录 + 伊森线三张字条（均吸附锚点）
        var labSpecs = new List<LeafSpawnSpec>
        {
            new LeafSpawnSpec(-131.2327f, -3.2953f, -357.7f, LeafNoteTpl, "leafnote", "实验室-1号与7号的对话记录"),
            new LeafSpawnSpec(-266.8349f, 4.941856f, -375.1903f, LeafHandoverTpl, "leafhandover", "实验室-47号实验体交接记录"),
            new LeafSpawnSpec(-204.9733f, 2.075845f, -302.1397f, LeafEthanNoteTpl, "leathanote", "实验室-实验员伊森写下的字条"),
            new LeafSpawnSpec(-137.0943f, 4.522728f, -419.2511f, LeafTerraNoteTpl, "leaterranote", "实验室-泰拉员工留下的纸条")
        };
        InjectLeafSpawnsInto(_locationTable.Laboratory, "Laboratory", labSpecs);

        // 新版本实验室事件图（laboratory_event）：上述字条同样注入，保证在新图里能刷新
        Location? labEvent = GetLeafLocationForSpawn("laboratory_event", "LaboratoryEvent");
        if (labEvent != null)
        {
            InjectLeafSpawnsInto(labEvent, "LaboratoryEvent", labSpecs);
        }

        // 工厂（白天/夜晚同坐标 26.3154, 4.454952, -22.73918）：13 号对话记录，同样吸附锚点
        var factorySpecs = new List<LeafSpawnSpec>
        {
            new LeafSpawnSpec(26.3154f, 4.454952f, -22.73918f, LeafNote2Tpl, "leafnote2", "工厂-1号与13号的对话记录")
        };
        InjectLeafSpawnsInto(_locationTable.Factory4Day, "Factory4Day", factorySpecs);
        InjectLeafSpawnsInto(_locationTable.Factory4Night, "Factory4Night", factorySpecs);

        // 新版本工厂事件图（factory_event）：13 号字条同样注入新图
        Location? factoryEvent = GetLeafLocationForSpawn("factory_event", "FactoryEvent");
        if (factoryEvent != null)
        {
            InjectLeafSpawnsInto(factoryEvent, "FactoryEvent", factorySpecs);
        }

        // 森林：1号与7号对话记录2（q224 任务物，吸附锚点）
        Location? woods = GetLeafLocationForSpawn("Woods", "Woods");
        if (woods != null)
        {
            InjectLeafSpawnsInto(woods, "Woods", new List<LeafSpawnSpec>
            {
                new LeafSpawnSpec(-1.659088f, -0.620564f, -70.40738f, LeafRecord2Tpl, "leafrecord2", "森林-1号与7号的对话记录2")
            });
        }

        // 灯塔：Lantern留下的字条 + 改造过的对讲机（章节2阶段2 两个 FindItem 目标物，固定坐标；Leaf.txt 12-05 版 272/279 行）。
        // v2.4.6：对讲机绑阶段2目标后走原生任务物品链（静态刷点 + QI 路由 + 撤离进藏身处任务收纳），不再需要任何额外处理。
        Location? lighthouse = GetLeafLocationForSpawn("Lighthouse", "Lighthouse");
        if (lighthouse != null)
        {
            InjectLeafSpawnsInto(lighthouse, "Lighthouse", new List<LeafSpawnSpec>
            {
                new LeafSpawnSpec(144.1302f, 3.675008f, -130.6575f, LanternNoteTpl, "lanternnote", "灯塔-Lantern留下的字条", true),
                new LeafSpawnSpec(144.6217f, 3.777997f, -131.0003f, LanternRadioTpl, "lanternradio", "灯塔-改造过的对讲机", true)
            });
        }

        // 街区：伊森最后字条（吸附锚点）
        Location? streets = GetLeafLocationForSpawn("TarkovStreets", "TarkovStreets");
        if (streets != null)
        {
            InjectLeafSpawnsInto(streets, "TarkovStreets", new List<LeafSpawnSpec>
            {
                new LeafSpawnSpec(-62.27306f, 5.691406f, 50.208f, LeafEthanLastNoteTpl, "lealastnote", "街区-伊森最后字条"),
                new LeafSpawnSpec(-62.90f, 6.00f, 50.40f, LeafUnknownNoteTpl, "leafunknownnote", "街区-不知谁写下的字条")
            });
        }

        // 五件信物：固定坐标刷新，不吸附锚点（坐标按 Leaf.txt 12-04 版 244~256 行对齐）
        if (lighthouse != null)
        {
            InjectLeafSpawnsInto(lighthouse, "Lighthouse", new List<LeafSpawnSpec>
            {
                new LeafSpawnSpec(443.1124f, 49.30454f, 458.8302f, LeafRelicEyeTpl, "reliceye", "灯塔-阿耳格斯之眼", true)
            });
        }

        Location? shoreline = GetLeafLocationForSpawn("Shoreline", "Shoreline");
        if (shoreline != null)
        {
            InjectLeafSpawnsInto(shoreline, "Shoreline", new List<LeafSpawnSpec>
            {
                new LeafSpawnSpec(-193.9384f, -54.71481f, 377.9717f, LeafRelicHeartTpl, "relicheart", "海岸线-史尔特尔之心", true)
            });
        }

        Location? icebreaker = GetLeafLocationForSpawn("Icebreaker", "Icebreaker");
        if (icebreaker != null)
        {
            InjectLeafSpawnsInto(icebreaker, "Icebreaker", new List<LeafSpawnSpec>
            {
                new LeafSpawnSpec(0.305073f, 43.301f, 42.57778f, LeafRelicTearTpl, "relictear", "破冰船-提坦尼亚之泪", true)
            });
        }

        Location? labyrinth = GetLeafLocationForSpawn("Labyrinth", "Labyrinth");
        if (labyrinth != null)
        {
            InjectLeafSpawnsInto(labyrinth, "Labyrinth", new List<LeafSpawnSpec>
            {
                new LeafSpawnSpec(1.844801f, -2.375345f, 48.4017f, LeafRelicHornTpl, "relichorn", "迷宫-弥诺陶洛斯之角", true)
            });
        }

        // 中心区：耶梦加得之鳞坐标对齐（59.24844, 23.41047, 171.4907）；2型血清（57.35371, 24.24042, 170.3945）
        // 由 LeafSerumSpawnPatch（Mod.V23.cs）按条件注入：完成 q232 且未完成 q233 且未持有任一血清时刷新。
        foreach (var (locId, mapLabel, propName) in new (string, string, string)[]
        {
            ("sandbox", "Sandbox", "Sandbox"),
            ("sandbox_start", "SandboxStart", "SandboxStart"),
            ("sandbox_high", "SandboxHigh", "SandboxHigh")
        })
        {
            Location? groundZero = GetLeafLocationForSpawn(locId, propName);
            if (groundZero != null)
            {
                InjectLeafSpawnsInto(groundZero, mapLabel, new List<LeafSpawnSpec>
                {
                    new LeafSpawnSpec(59.24844f, 23.41047f, 171.4907f, LeafRelicScaleTpl, "relicscale", "中心区-耶梦加得之鳞", true)
                });
            }
        }
    }

    /// <summary>按 LocationTable 属性名取地图；属性在旧版 Core 不存在时回退遍历，按 Base.Id 匹配（对齐 Aster 实现）</summary>
    private Location? GetLeafLocationForSpawn(string locationId, params string[] propNames)
    {
        foreach (string n in propNames)
        {
            if (typeof(LocationTable).GetProperty(n)?.GetValue(_locationTable) is Location loc && loc.Base != null)
            {
                return loc;
            }
        }
        foreach (var prop in typeof(LocationTable).GetProperties())
        {
            if (prop.PropertyType != typeof(Location)) continue;
            if (prop.GetValue(_locationTable) is not Location loc || loc.Base == null) continue;
            if (loc.Base.Id.ToString() == locationId)
            {
                Detail("[Leaf] Location matched by Base.Id " + locationId + " via property " + prop.Name);
                return loc;
            }
        }
        _logger.Warning("[Leaf] Location not found for spawn injection: " + locationId + " (tried: " + string.Join(",", propNames) + ")");
        return null;
    }

    private sealed record LeafSpawnSpec(float X, float Y, float Z, string Tpl, string Suffix, string Label, bool ForcePos = false);

    private void InjectLeafSpawnsInto(Location? location, string mapLabel, List<LeafSpawnSpec> specs)
    {
        var looseLoot = location?.LooseLoot;
        if (looseLoot == null)
        {
            _logger.Warning("[Leaf] 无法注入任务物品刷点 " + mapLabel + ": LooseLoot 为空");
            return;
        }

        looseLoot.AddTransformer(ll =>
        {
            if (ll?.Spawnpoints == null || ll.SpawnpointsForced == null)
            {
                return ll;
            }

            List<Spawnpoint> forced = new List<Spawnpoint>(ll.SpawnpointsForced);
            HashSet<string> usedAnchorIds = new HashSet<string>();
            foreach (LeafSpawnSpec spec in specs)
            {
                // 吸附：找距离目标坐标最近的原生战利品锚点，沿用锚点已经过地面/容器校验的位置、
                // 朝向、GroupPositions 与物理标志，只把根物品和 Items 换成字条，避免绝对坐标刷在半空。
                Spawnpoint? nearest = null;
                double best = double.MaxValue;
                foreach (Spawnpoint sp in ll.Spawnpoints)
                {
                    if (sp.Template == null || usedAnchorIds.Contains(sp.Template.Id))
                    {
                        continue;
                    }
                    Vector3 p = sp.Template.Position;
                    double dx = p.X - spec.X;
                    double dy = p.Y - spec.Y;
                    double dz = p.Z - spec.Z;
                    double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (dist < best)
                    {
                        best = dist;
                        nearest = sp;
                    }
                }

                MongoId newItemId = new MongoId();
                List<SptLootItem> newItems = new List<SptLootItem>
                {
                    new SptLootItem
                    {
                        Id = newItemId,
                        Template = new MongoId(spec.Tpl),
                        Upd = new Upd { StackObjectsCount = 1.0 }
                    }
                };

                SpawnpointTemplate newTpl;
                if (spec.ForcePos)
                {
                    // 固定刷点：不借用锚点位置，直接放到文档给定坐标；干净的标准任务物品模板，避免 Root/分类不兼容。
                    newTpl = new SpawnpointTemplate
                    {
                        Id = "leaf_force_" + spec.Suffix,
                        IsContainer = false,
                        UseGravity = false,
                        RandomRotation = false,
                        Position = new Vector3(spec.X, spec.Y, spec.Z),
                        Rotation = new Vector3(0, 0, 0),
                        IsAlwaysSpawn = true,
                        IsGroupPosition = false,
                        GroupPositions = new List<GroupPosition>(),
                        Root = (string)newItemId,
                        Items = newItems
                    };

                    // 有锚点只复用其 Spawnpoint 外壳（不借位置/朝向），无锚点则新建独立 Spawnpoint。
                    Spawnpoint shell = nearest ?? new Spawnpoint();
                    forced.Add(shell with
                    {
                        Probability = 1.0,
                        ItemDistribution = null,
                        Template = newTpl
                    });
                    SpawnInjected("[Leaf] 固定刷点已注入 " + spec.Label + " @ " + mapLabel
                        + " (坐标=" + spec.X.ToString("0.00") + "," + spec.Y.ToString("0.00") + "," + spec.Z.ToString("0.00") + ")");
                    continue;
                }

                if (nearest?.Template == null)
                {
                    _logger.Warning("[Leaf] 找不到可吸附的刷点锚点: " + spec.Label + " @ " + mapLabel);
                    continue;
                }

                SpawnpointTemplate src = nearest.Template!;
                newTpl = src with
                {
                    Id = "leaf_anchor_" + spec.Suffix,
                    IsAlwaysSpawn = true,
                    IsGroupPosition = false,
                    GroupPositions = new List<GroupPosition>(),
                    Root = (string)newItemId,
                    Items = newItems
                };

                forced.Add(nearest with
                {
                    Probability = 1.0,
                    ItemDistribution = null,
                    Template = newTpl
                });
                usedAnchorIds.Add(src.Id);
                SpawnInjected("[Leaf] 任务物品刷点已注入 " + spec.Label + " @ " + mapLabel
                    + " (吸附锚点=" + best.ToString("0.00") + "m)");
            }
            ll.SpawnpointsForced = forced;
            return ll;
        });
    }

    // ==================== 章节容器 + 笔记 ====================

    private void CreateLeafChapter()
    {
        string q = ChapterQuestId;
        Quest chapter = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>(),
            AvailableForFinish = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Stage1QuestId, QuestStatusEnum.Success),
                QuestStatusCondition(LeafCondId(), 1, Stage2QuestId, QuestStatusEnum.Success),
                QuestStatusCondition(LeafCondId(), 2, Stage3QuestId, QuestStatusEnum.Success),
                QuestStatusCondition(LeafCondId(), 3, Stage4QuestId, QuestStatusEnum.Success),
                QuestStatusCondition(LeafCondId(), 4, Stage5QuestId, QuestStatusEnum.Success),
                QuestStatusCondition(LeafCondId(), 5, Stage6QuestId, QuestStatusEnum.Success),
                // 12.17 版：章节一收尾新增阶段7（血清/字条）与阶段8（二选一结局）
                QuestStatusCondition(LeafCondId(), 6, Stage7QuestId, QuestStatusEnum.Success),
                QuestStatusCondition(LeafCondId(), 7, Stage8QuestId, QuestStatusEnum.Success)
            },
            // 对齐原生收尾环 68da36cf：AutoStart=CompletableItem(字条)
            AutoStart = new List<QuestCondition>
            {
                CompletableItemCondition(LeafCondId(), 0, LeafNoteTpl)
            },
            Fail = new List<QuestCondition>()
        });
        chapter.Type = QuestTypeEnum.Completion;
        chapter.Image = ChapterBannerImage;
        chapter.Icon = ChapterIconPath;
        chapter.IsStoryQuest = true;
        chapter.Notes = null;

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = chapter,
            Locales = LeafQuestLocales(chapter, new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = ChapterName,
                ["description"] = Blank,
                ["note"] = Blank,
                ["startedMessageText"] = Blank,
                ["successMessageText"] = Blank,
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, "章节 · " + ChapterName);

        // 章节笔记：六个阶段各一条 Started 笔记（BuildTaskChapters 据此建立任务→章节映射）
        foreach (string noteId in new[] { ChapterNote1Id, ChapterNote2Id, ChapterNote3Id, ChapterNote4Id, ChapterNote5Id, ChapterNote6Id, ChapterNote7Id, ChapterNote8Id, ChapterEndNote1Id })
        {
            _templateTable.MainQuestNotes.Add(new MainQuestNotes
            {
                Id = noteId,
                ChapterId = ChapterQuestId,
                Links = new QuestChapterLinks(),
                ConditionIds = new List<string>()
            });
        }
        _globalTable.Configuration.QuestSettings.Chapters.Add(new QuestChapter
        {
            ChapterId = ChapterQuestId
        });
        Detail("[Leaf] 章节已注册: " + ChapterQuestId + " (" + ChapterName + ", 8 阶段)");
    }

    /// <summary>
    /// 原生 BEAR 链 68d96e13 同款 hidden Discover 注册环：AFF=FindItem(字条)+CompletableItem(字条)。
    /// FindItem 把字条注册为战局内可拾取的任务目标；隐藏任务不在任务面板显示，拾取后由标记环/阶段环接续。
    /// </summary>
    private void CreateLeafNoteRegisterQuest()
    {
        string q = LeafNoteRegisterQuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>(),
            AvailableForFinish = new List<QuestCondition>
            {
                FindItemCondition(LeafCondId(), 0, LeafNoteTpl),
                CompletableItemCondition(LeafCondId(), 1, LeafNoteTpl)
            },
            AutoStart = new List<QuestCondition>(),
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.Discover;
        quest.IsStoryQuest = false;
        quest.InstantComplete = true;
        quest.NotDisplayedQuest = true;

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = Blank,
                ["description"] = Blank,
                ["note"] = Blank,
                ["startedMessageText"] = Blank,
                ["successMessageText"] = Blank,
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, "注册环 · 字条目标登记");
    }

    // ==================== 章节四阶段 ====================

    /// <summary>
    /// 原生 Batya 同款「标记任务」：照 quests.json 的 68d6894a05ab6c954c01f65e 一比一复制——
    /// type=PickUp、AFS 为空、AFF=CompletableItem(字条, isCompleted=true)、instantComplete=true。
    /// 原生链路：读/捡该物品 → 这条任务的 AFF 满足并完成 → QuestHelper.RecordCompletableItems 写入
    /// profile.CompletableItems[字条]=true → 章节起始任务（AFS+AutoStart 都是 CompletableItem(字条)）才能开启。
    /// 与原生 68d6894a 一致，标记任务对客户端可见（notDisplayedQuest=false），由客户端在拾取后驱动完成。
    /// </summary>
    private void CreateLeafNoteMarkerQuest()
    {
        string q = LeafNoteMarkerQuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>(),
            AvailableForFinish = new List<QuestCondition>
            {
                CompletableItemCondition(LeafCondId(), 0, LeafNoteTpl)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.PickUp;
        quest.IsStoryQuest = true;
        quest.InstantComplete = true;
        // 标记环不在任务面板显示：章节阶段任务才是玩家可见的主线，此环只负责把字条记入 CompletableItems。
        quest.NotDisplayedQuest = true;

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = "字条标记",
                ["description"] = Blank,
                ["note"] = Blank,
                ["startedMessageText"] = Blank,
                ["successMessageText"] = Blank,
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, "标记任务 · 字条已读");
    }

    // 阶段 1：在实验室搜索并撤离一次（找到字条即自动开启）
    private void CreateLeafStage1()
    {
        string q = Stage1QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                CompletableItemCondition(LeafCondId(), 0, LeafNoteTpl)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                CounterCondition(LeafCondId(), 0, LeafCondId(), new List<QuestConditionCounterCondition>
                {
                    // 离开实验室即算完成：存活 / 转场 / 死亡 / 迷路撤离 / 离场 / 失联 全部计入。
                    ExitStatusSub(LeafCondId(), "Survived", "Transit", "Killed", "Runner", "Left", "MissingInAction"),
                    LocationSub(LeafCondId(), "laboratory", "laboratory_dark", "laboratory_event")
                }, 1.0)
            },
            AutoStart = new List<QuestCondition>
            {
                CompletableItemCondition(LeafCondId(), 0, LeafNoteTpl)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdLaboratory;
        quest.IsStoryQuest = true; // Aster: story 阶段任务 IsStoryQuest=true
        quest.InstantComplete = true; // 原生 68caba27 同款：拾取开启任务 instantComplete=true
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = ChapterNote1Id,
            ["Success"] = null,
            ["Fail"] = null
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "在实验室搜索并撤离一次"),
                StageTexts(q, ChapterNote1Id,
                    "在实验室里，你找到了一张记录着对话的字条，这即使在塔科夫也算少见，到底是谁会在什么情况下用纸笔记录下两个人的对话？上面提到有一个叫Leaf的人留在了实验室，这附近能藏匿的地方并不多，找到这个人应该不算难事。",
                    Blank))
        });
        LogLeafQuestResult(result, "阶段1 · 在实验室搜索并撤离一次");
    }

    // 阶段 2：和Leaf交谈（完成 211 后完成）
    private void CreateLeafStage2()
    {
        string q = Stage2QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Stage1QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest211Id, QuestStatusEnum.Success)
            },
            Fail = new List<QuestCondition>()
        });
        quest.IsStoryQuest = true; // Aster: story 阶段任务 IsStoryQuest=true
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = ChapterNote2Id,
            ["Success"] = null,
            ["Fail"] = null
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "和Leaf交谈"),
                StageTexts(q, ChapterNote2Id,
                    "几经波折之后，你找到了一扇被隐藏起来的暗门，很显然，有人在里面，进去和她谈谈吧。",
                    Blank))
        });
        LogLeafQuestResult(result, "阶段2 · 和Leaf交谈");
    }

    // 阶段 3：提升Leaf对你的信任，再次拜访她。（完成 216 疑问后完成）
    private void CreateLeafStage3()
    {
        string q = Stage3QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                // 章节内链：上一阶段 Success 后开启，避免章节外任务条件打断 AFS 链
                QuestStatusCondition(LeafCondId(), 0, Stage2QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest216Id, QuestStatusEnum.Success)
            },
            Fail = new List<QuestCondition>()
        });
        quest.IsStoryQuest = true; // Aster: story 阶段任务 IsStoryQuest=true
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = ChapterNote3Id,
            ["Success"] = null,
            ["Fail"] = null
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "提升Leaf对你的信任，再次拜访她。"),
                StageTexts(q, ChapterNote3Id,
                    "你找到了Leaf，她非常警惕，你从她口中多少得到了一些信息，写下那张字条的人很显然是Leaf的朋友，而现在这两个人已经消失不见，或许她们已经丢下了Leaf，又或许只是暂时离开了，但不论如何，你不能对此视而不见，先争取Leaf的信任吧。",
                    Blank))
        });
        LogLeafQuestResult(result, "阶段3 · 提升Leaf对你的信任，再次拜访她。");
    }

    // 阶段 4：帮助Leaf找到更多字条。（阶段3完成后开启）
    // Leaf.txt 12-04 版：两个目标都改为真实完成条件——C0 找到森林的字条（对话记录2）、C1 完成 225 对话任务。
    private void CreateLeafStage4()
    {
        string q = Stage4QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                // 章节内链：上一阶段 Success 后开启，避免章节外任务条件打断 AFS 链
                QuestStatusCondition(LeafCondId(), 0, Stage3QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                // C0 帮助Leaf找到更多字条。→ 找到森林的「1号与7号的对话记录2」后完成
                FindItemCondition(LeafCondId(), 0, LeafRecord2Tpl),
                // C1 继续提升Leaf对你的信任，再次拜访她。→ 完成 225 对话任务后完成
                QuestStatusCondition(LeafCondId(), 1, Quest225Id, QuestStatusEnum.Success)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdWoods;
        quest.IsStoryQuest = true; // Aster: story 阶段任务 IsStoryQuest=true
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = ChapterNote4Id,
            ["Success"] = null,
            ["Fail"] = null
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "帮助Leaf找到更多字条。", "提升Leaf对你的信任，再次拜访她。"),
                StageTexts(q, ChapterNote4Id,
                    "在初步取得信任之后，Leaf依然对和自己朋友有关的消息守口如瓶，但她毫无保留的向你坦诚了自己的一切，连自己曾经是实验体的事情也毫无隐瞒。她想要你为她找到更多她的朋友所写下的字条，作为交换，Leaf会给你很多货币。",
                    "实验室通向外界的道路并不算多，沿路寻找可能会有所发现"))
        });
        LogLeafQuestResult(result, "阶段4 · 帮助Leaf找到更多字条。");
    }

    // 阶段 5：找到血清，帮助Leaf离开实验室。（完成 235 对话任务后完成）
    private void CreateLeafStage5()
    {
        string q = Stage5QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                // Leaf.txt 章节5：完成 阶段4 后开启
                QuestStatusCondition(LeafCondId(), 0, Stage4QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                // 阶段5仅保留单一目标：完成 q235「找到血清，帮助Leaf离开实验室」。
                // 原「在实验室找到和血清有关的线索」(FindItem f022) 已移除：f022 为证据类字条，拾取后自动入册并从背包消失，实体目标无法完成。
                QuestStatusCondition(LeafCondId(), 0, Quest235Id, QuestStatusEnum.Success)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdLaboratory;
        quest.IsStoryQuest = true;
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = ChapterNote5Id,
            ["Success"] = null,
            ["Fail"] = null
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "找到血清，帮助Leaf离开实验室。"),
                StageTexts(q, ChapterNote5Id,
                    "Leaf向你提出了一个请求，她想要离开实验室去帮助她的家人，然而，Leaf目前的身体状况却完全不支持她走出这里。过去的她是依靠一份血清才做到了这点，查找与那份血清有关的线索，帮助她离开实验室吧。",
                    Blank))
        });
        LogLeafQuestResult(result, "阶段5 · 找到血清，帮助Leaf离开实验室");
    }

    // 阶段 6：和Leaf一起度过在海边小屋的生活。（占位：文档未给完成条件，目标持续显示）
    private void CreateLeafStage6()
    {
        string q = Stage6QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Stage5QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest243Id, QuestStatusEnum.Success)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdLighthouse;
        quest.IsStoryQuest = true;
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = ChapterNote6Id,
            ["Success"] = null,
            ["Fail"] = null
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "和Leaf一起度过在海边小屋的生活。"),
                StageTexts(q, ChapterNote6Id,
                    "你帮助Leaf离开了实验室，带着她一起前往了灯塔的海边。这里并不是什么好地方，常年的交火和混乱让这里根本没有像样的沙滩，连海面都阴冷的要命。但看上去，Leaf从来都没有那么开心过。\n无论这种幸福有多么虚假，你都要想办法让它一直延续下去。",
                    Blank))
        });
        LogLeafQuestResult(result, "阶段6 · 和Leaf一起度过在海边小屋的生活");
    }

    // ==================== 章节二「遗弃者们」（与章节一同一套四环链路）====================

    private void CreateLeafChapter2()
    {
        string q = Chapter2QuestId;
        Quest chapter = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>(),
            AvailableForFinish = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Chapter2StageQuestId, QuestStatusEnum.Success),
                QuestStatusCondition(LeafCondId(), 1, Chapter2Stage2QuestId, QuestStatusEnum.Success),
                QuestStatusCondition(LeafCondId(), 2, Chapter2Stage3QuestId, QuestStatusEnum.Success),
                QuestStatusCondition(LeafCondId(), 3, Chapter2Stage4QuestId, QuestStatusEnum.Success),
                // 12.17 版：章节二新增阶段5（实验员笔记 + q244）与阶段6（Lantern 字条）
                QuestStatusCondition(LeafCondId(), 4, Chapter2Stage5QuestId, QuestStatusEnum.Success),
                QuestStatusCondition(LeafCondId(), 5, Chapter2Stage6QuestId, QuestStatusEnum.Success),
                // 12.24 版：章节二新增阶段7（帮助遗弃者们救出骑士 = 完成 Aster q37 黑色军团）
                QuestStatusCondition(LeafCondId(), 6, Chapter2Stage7QuestId, QuestStatusEnum.Success)
            },
            // 对齐章节一容器：AutoStart=CompletableItem(13号字条)
            AutoStart = new List<QuestCondition>
            {
                CompletableItemCondition(LeafCondId(), 0, LeafNote2Tpl)
            },
            Fail = new List<QuestCondition>()
        });
        chapter.Type = QuestTypeEnum.Completion;
        chapter.Image = Chapter2BannerImage;
        chapter.Icon = Chapter2IconPath;
        chapter.IsStoryQuest = true;
        chapter.Notes = null;

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = chapter,
            Locales = LeafQuestLocales(chapter, new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = Chapter2Name,
                ["description"] = Blank,
                ["note"] = Blank,
                ["startedMessageText"] = Blank,
                ["successMessageText"] = Blank,
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, "章节二 · " + Chapter2Name);

        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Chapter2Note1Id,
            ChapterId = Chapter2QuestId,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        foreach (string noteId in new[] { Chapter2Note2Id, Chapter2Note3Id, Chapter2Note4Id, Chapter2Note5Id, Chapter2Note6Id, Chapter2Note7Id, ChapterEndNote2Id })
        {
            _templateTable.MainQuestNotes.Add(new MainQuestNotes
            {
                Id = noteId,
                ChapterId = Chapter2QuestId,
                Links = new QuestChapterLinks(),
                ConditionIds = new List<string>()
            });
        }
        _globalTable.Configuration.QuestSettings.Chapters.Add(new QuestChapter
        {
            ChapterId = Chapter2QuestId
        });
        Detail("[Leaf] 章节二已注册: " + Chapter2QuestId + " (" + Chapter2Name + ", 4 阶段)");
    }

    /// <summary>章节二隐藏 Discover 登记环：AFF=FindItem(13号字条)+CompletableItem(13号字条)，与 f011 同构</summary>
    private void CreateLeafNote2RegisterQuest()
    {
        string q = LeafNote2RegisterQuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>(),
            AvailableForFinish = new List<QuestCondition>
            {
                FindItemCondition(LeafCondId(), 0, LeafNote2Tpl),
                CompletableItemCondition(LeafCondId(), 1, LeafNote2Tpl)
            },
            AutoStart = new List<QuestCondition>(),
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.Discover;
        quest.IsStoryQuest = false;
        quest.InstantComplete = true;
        quest.NotDisplayedQuest = true;

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = Blank,
                ["description"] = Blank,
                ["note"] = Blank,
                ["startedMessageText"] = Blank,
                ["successMessageText"] = Blank,
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, "章节二登记环 · 13号字条目标登记");
    }

    /// <summary>章节二隐藏 PickUp 标记环：完成时把13号字条写入 CompletableItems，与 f001 同构</summary>
    private void CreateLeafNote2MarkerQuest()
    {
        string q = LeafNote2MarkerQuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>(),
            AvailableForFinish = new List<QuestCondition>
            {
                CompletableItemCondition(LeafCondId(), 0, LeafNote2Tpl)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.PickUp;
        quest.IsStoryQuest = true;
        quest.InstantComplete = true;
        quest.NotDisplayedQuest = true;

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = "字条标记",
                ["description"] = Blank,
                ["note"] = Blank,
                ["startedMessageText"] = Blank,
                ["successMessageText"] = Blank,
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, "章节二标记任务 · 13号字条已读");
    }

    // 章节二阶段1：找到13号字条自动开启；Leaf.txt 12-04 版改为真实完成——找到「1号与7号的对话记录2」后完成。
    private void CreateLeafChapter2Stage()
    {
        string q = Chapter2StageQuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                CompletableItemCondition(LeafCondId(), 0, LeafNote2Tpl)
            },
            // Leaf.txt 12-04 版：目标「继续寻找遗弃者们留下的对话记录。」→ 找到1号与7号的对话记录2后完成。
            // 用 FindItem（f02b 不写 CompletableItems，无接取即完成风险；玩家已完成 224 时接取即满足，语义正确）。
            AvailableForFinish = new List<QuestCondition>
            {
                FindItemCondition(LeafCondId(), 0, LeafRecord2Tpl)
            },
            AutoStart = new List<QuestCondition>
            {
                CompletableItemCondition(LeafCondId(), 0, LeafNote2Tpl)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdWoods;
        quest.IsStoryQuest = true;
        quest.InstantComplete = true;
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = Chapter2Note1Id,
            ["Success"] = null,
            ["Fail"] = null
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "继续寻找遗弃者们留下的对话记录。"),
                StageTexts(q, Chapter2Note1Id,
                    "你找到了一张记录着对话的字条，在这张字条里有很多重要的信息，Linna和她所带领的人称自己为遗弃者，她们或许是一个已经在塔科夫隐匿了多年的组织。或许继续搜索类似的字条能够让你更深入的了解这个组织。",
                    Blank))
        });
        LogLeafQuestResult(result, "章节二阶段1 · 继续寻找遗弃者们留下的对话记录");
    }

    // 章节二阶段2：调查灯塔的海边小屋 + 找到Lantern可能留下的痕迹（两个目标全完成才算完成）。
    // v2.4.6：新增 C1=对讲机（FindItem），对讲机从此走正式任务物品链（刷点/计数/归宿全由任务机制接管）。
    private void CreateLeafChapter2Stage2()
    {
        string q = Chapter2Stage2QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Chapter2StageQuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                FindItemCondition(LeafCondId(), 0, LanternNoteTpl),
                // C1：找到改造过的对讲机（Leaf.txt 12-05 版 279 行；阶段3简介「拿走它，等待Lantern呼叫你吧」）
                FindItemCondition(LeafCondId(), 1, LanternRadioTpl)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdLighthouse;
        quest.IsStoryQuest = true;
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = Chapter2Note2Id,
            ["Success"] = null,
            ["Fail"] = null
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "调查灯塔的海边小屋。（找到Lantern留下的字条完成）。",
                    "找到Lantern可能留下的痕迹。"),
                StageTexts(q, Chapter2Note2Id,
                    "你找到了第三张对话记录，在这份记录里，此前和Linna交流过的Lantern因为某些原因离开了，上面提到了她可能会前往海边的房子，这或许是接触这个组织的好机会，海边的房子不算难找，先从灯塔的海边开始吧。",
                    Blank))
        });
        LogLeafQuestResult(result, "章节二阶段2 · 调查灯塔的海边小屋 + 找到痕迹");
    }

    // 章节二阶段3：等待Lantern的呼叫（完成 q232）。v2.4.0：无线电方案弃用，不再要求藏身处电台。
    private void CreateLeafChapter2Stage3()
    {
        string q = Chapter2Stage3QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Chapter2Stage2QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                // C0 等待Lantern的呼叫。→ 完成 q232 对话任务后完成（v2.4.0：删电台目标）
                QuestStatusCondition(LeafCondId(), 0, Quest232Id, QuestStatusEnum.Success)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.IsStoryQuest = true;
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = Chapter2Note3Id,
            ["Success"] = null,
            ["Fail"] = null
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "等待Lantern的呼叫。"),
                StageTexts(q, Chapter2Note3Id,
                    "你找到了Lantern留下的一张字条，就仿佛她知道你会来这里一样，她警告你不要再寻找遗弃者们的踪迹，并且留下了一个改造过的对讲机，拿走它，等待Lantern呼叫你吧。",
                    Blank))
        });
        LogLeafQuestResult(result, "章节二阶段3 · 等待Lantern的呼叫");
    }

    // 章节二阶段4：暂时放弃寻找遗弃者们留下的踪迹，继续等待Lantern的呼叫。（占位：文档未给完成条件）
    private void CreateLeafChapter2Stage4()
    {
        string q = Chapter2Stage4QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Chapter2Stage3QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest241Id, QuestStatusEnum.Success),
                FindItemCondition(LeafCondId(), 1, SerumType2Tpl)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.IsStoryQuest = true;
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = Chapter2Note4Id,
            ["Success"] = null,
            ["Fail"] = null
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "继续等待Lantern的呼叫。", "找到Lantern留下的血清。"),
                StageTexts(q, Chapter2Note4Id,
                    "Lantern和她曾经所属的遗弃者，是一群被泰拉集团抛弃了的实验体。\n这群自认为没有过去、也没有未来的人，究竟在这座城市里做着什么？Lantern不希望你再继续进行调查，她希望你可以就此收手，并且绝对不要抛下Leaf。作为交换，Lantern会交给你两张可以离开这里的通行证。",
                    Blank))
        });
        LogLeafQuestResult(result, "章节二阶段4 · 暂时放弃寻找遗弃者们留下的踪迹");
    }

    /// <summary>HideoutArea 条件（照原版 quests.json 的 hideout 条件样例：情报中心 areaType=11）</summary>
    private static QuestCondition HideoutAreaCondition(string id, int index, int areaType, double level)
    {
        return new QuestCondition
        {
            Id = new MongoId(id),
            Index = index,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            Value = level,
            CompareMethod = ">=",
            Type = "HideoutArea",
            Target = new ListOrT<string>(new List<string> { areaType.ToString() }, null),
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = true,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "HideoutArea",
            CompleteInSeconds = 0.0,
            IsNotGroupProgress = false,
            Properties = new QuestConditionProperties
            {
                Index = index,
                DynamicLocale = false,
                VisibilityConditions = new List<object>(),
                GlobalQuestCounterId = "",
                ParentId = ""
            }
        };
    }

    /// <summary>阶段任务的目标文本：locale key 就是 AFF 条件 id，按条件顺序一一对应</summary>
    private static Dictionary<string, string> GoalTexts(Quest quest, params string[] goals)
    {
        Dictionary<string, string> texts = new Dictionary<string, string>();
        List<QuestCondition> conds = quest.Conditions.AvailableForFinish;
        for (int i = 0; i < goals.Length && i < conds.Count; i++)
        {
            texts[(string)conds[i].Id] = goals[i];
        }
        return texts;
    }

    /// <summary>阶段任务的通用文本：name / description（顶部简介）/ note（底部提示）</summary>
    private static Dictionary<string, string> StageTexts(string q, string noteId, string description, string note,
        string? successNoteId = null, string? successNoteText = null)
    {
        Dictionary<string, string> texts = new Dictionary<string, string>
        {
            ["name"] = Blank,
            ["description"] = description,
            ["note"] = note,
            ["startedMessageText"] = description,
            ["successMessageText"] = Blank,
            ["failMessageText"] = Blank,
            ["acceptPlayerMessage"] = Blank,
            ["declinePlayerMessage"] = Blank,
            ["completePlayerMessage"] = Blank,
            ["changeQuestMessageText"] = Blank
        };
        texts[noteId + " questNoteText"] = description;
        if (!string.IsNullOrEmpty(successNoteId))
        {
            texts[successNoteId + " questNoteText"] = successNoteText ?? Blank;
        }
        return texts;
    }

    // ==================== 211 沉默之人 / 216 疑问（对话任务）====================

    private void CreateLeafQuest211()
    {
        string q = Quest211Id;
        // 211 沉默之人：Leaf 商人本身由阶段1完成/阶段2进入解锁，商人解锁后 211 即为可接取，
        // 玩家在对话入口进 f400 后由 AcceptQuest 行正式接取（Aster 对话任务同款流程）。
        // v2.3.7：模板必须挂 AFS 前置（阶段1 Success，与收敛层解锁条件同口径）。空前置会让
        // /client/quest/list 对任何档案（含商人未解锁的新档）都把 211 当可接任务下发，
        // 消息中心随之冒出 Leaf 的访问邀请——商人上锁只挡商人页，挡不住邀请管线。
        // 解锁后收敛层仍幂等置 AvailableForStart（Mod.QuestSync.cs），邀请照常出现；
        // 已接取/已完成（Started/Success）的档案不受影响（收敛层只升不降）。
        Quest quest = NewDialogueQuest(q, Quest211DialogueId, new List<QuestCondition>
        {
            QuestStatusCondition(LeafCondId(), 0, Stage1QuestId, QuestStatusEnum.Success)
        }, Quest211DoneVar);

        CreateQuestResult result = CreateLeafDialogueQuest(quest, "211 · 沉默之人");
        LogLeafQuestResult(result, "211 · 沉默之人");
    }

    private void CreateLeafQuest216()
    {
        string q = Quest216Id;
        // 216 疑问：Leaf 好感度达到 2 级后开启（TraderLoyalty，>=2）。
        Quest quest = NewDialogueQuest(q, Quest216DialogueId, new List<QuestCondition>
        {
            TraderLoyaltyCondition(LeafCondId(), 0, TraderId, 2)
        }, Quest216DoneVar);

        CreateQuestResult result = CreateLeafDialogueQuest(quest, "216 · 疑问");
        LogLeafQuestResult(result, "216 · 疑问");
    }

    /// <summary>对话任务骨架（照 Aster q28）：NotDisplayedQuest + 绑定对话元素 + InLobby 邮件提醒 + instantComplete</summary>
    private Quest NewDialogueQuest(string q, string dialogueId, List<QuestCondition> preQuests, string doneVar)
    {
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = preQuests,
            AvailableForFinish = new List<QuestCondition>
            {
                GlobalVariableCondition(LeafCondId(), 0, doneVar, 1.0, "==")
            },
            Fail = new List<QuestCondition>()
        });
        quest.Type = QuestTypeEnum.Completion;
        quest.Location = "any";
        quest.IsStoryQuest = false;
        quest.NotDisplayedQuest = true;
        quest.DialogueId = new MongoId(dialogueId);
        quest.MailSettings = new QuestMailSettings
        {
            IsEnabled = true,
            FromTraderId = new MongoId(TraderId),
            EntryPoint = "InLobby",
            DialogueId = new MongoId(dialogueId),
            DialogueTraderId = new MongoId(TraderId),
            WhileAvailableMessageText = q + " whileAvailableMessageText"
        };
        return quest;
    }

    private CreateQuestResult CreateLeafDialogueQuest(Quest quest, string label)
    {
        string q = quest.Id;
        Dictionary<string, Dictionary<string, string>> locales = LeafQuestLocales(quest,
            new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = label.Contains("沉默") ? "沉默之人" : "疑问",
                ["description"] = Blank,
                ["note"] = Blank,
                ["startedMessageText"] = Blank,
                ["successMessageText"] = Blank,
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            });
        foreach (string lang in locales.Keys.ToList())
        {
            locales[lang][q + " whileAvailableMessageText"] = Blank;
        }
        return _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = locales
        });
    }

    // ==================== 212~215 击杀任务 ====================

    private void CreateLeafKillQuests()
    {
        // 212 Raider（奖励按 Leaf.txt 12-04 版改档：80000exp + 0.1 + 力量/耐力/弹匣各+5）
        CreateLeafKillQuest(Quest212Id, "Raider", "Leaf要杀这个。", "击杀五名Raider",
            new List<QuestConditionCounterCondition> { KillsSub(LeafCondId(), "Savage", null, 0.0, RaiderRoles) },
            5.0, 80000.0, 0.1, null, 0.0, null, "······");

        // 213 Scav（同 212 改档）
        CreateLeafKillQuest(Quest213Id, "Scav", "还有这个。", "击杀五名Scav",
            new List<QuestConditionCounterCondition> { KillsSub(LeafCondId(), "Savage", null, 0.0, ScavRoles) },
            5.0, 80000.0, 0.1, null, 0.0, null, "······");

        // 214 Usec（同 212 改档）
        CreateLeafKillQuest(Quest214Id, "Usec", "这个也要。", "击杀三名Usec",
            new List<QuestConditionCounterCondition> { KillsSub(LeafCondId(), "Usec", null, 0.0) },
            3.0, 80000.0, 0.1, null, 0.0, null, "······");

        // 215 Black Division：击杀 50 + 上交 10 份黑色军团狗牌
        CreateLeafBlackDivisionQuest();
    }

    private void CreateLeafKillQuest(string q, string name, string description, string goalText,
        List<QuestConditionCounterCondition> kills, double killCount, double exp, double standing,
        string? skill, double skillPoints, string? acceptText, string successText)
    {
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest211Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                CounterCondition(LeafCondId(), 0, LeafCondId(), kills, killCount)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Type = QuestTypeEnum.Elimination;
        // 普通可见击杀任务：对齐原生/Aster，InstantComplete=false，靠 Counter 击杀条件驱动完成。
        quest.InstantComplete = false;
        quest.Rewards = new Dictionary<string, List<Reward>>
        {
            ["Started"] = new List<Reward>(),
            ["Success"] = new List<Reward>
            {
                ExpReward(LeafRewardId(), exp),
                StandingReward(LeafRewardId(), TraderId, standing),
                // 212~214 改档：+5力量 / +5耐力 / +5弹匣训练（skill=null 时跳过旧的单技能奖励）
                SkillReward(LeafRewardId(), "Strength", 500.0),
                SkillReward(LeafRewardId(), "Endurance", 500.0),
                SkillReward(LeafRewardId(), "MagDrills", 500.0)
            },
            ["Fail"] = new List<Reward>()
        };
        if (!string.IsNullOrEmpty(skill))
        {
            quest.Rewards["Success"].Add(SkillReward(LeafRewardId(), skill, skillPoints));
        }

        string goalCondId = quest.Conditions.AvailableForFinish[0].Id;
        Dictionary<string, string> condTexts = new Dictionary<string, string> { [goalCondId] = goalText };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, condTexts, new Dictionary<string, string>
            {
                ["name"] = name,
                ["description"] = description,
                ["note"] = Blank,
                ["startedMessageText"] = description,
                ["successMessageText"] = successText,
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = acceptText ?? Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, name);
    }

    private void CreateLeafBlackDivisionQuest()
    {
        string q = Quest215Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest211Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                CounterCondition(LeafCondId(), 0, LeafCondId(), new List<QuestConditionCounterCondition>
                {
                    KillsSub(LeafCondId(), "Savage", null, 0.0, BlackDivisionRoles)
                }, 50.0),
                HandoverCondition(LeafCondId(), 1, BdDogtags, 10.0, false)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Type = QuestTypeEnum.Elimination;
        quest.InstantComplete = false;
        quest.Rewards = new Dictionary<string, List<Reward>>
        {
            ["Started"] = new List<Reward>(),
            ["Success"] = new List<Reward>
            {
                // 文档 12-04 版 215 改档：300000exp + 1.8 + 六技能各+10
                ExpReward(LeafRewardId(), 300000.0),
                StandingReward(LeafRewardId(), TraderId, 1.8),
                SkillReward(LeafRewardId(), "Strength", 1000.0),
                SkillReward(LeafRewardId(), "Endurance", 1000.0),
                SkillReward(LeafRewardId(), "MagDrills", 1000.0),
                SkillReward(LeafRewardId(), "AimDrills", 1000.0),
                SkillReward(LeafRewardId(), "Attention", 1000.0),
                SkillReward(LeafRewardId(), "Search", 1000.0)
            },
            ["Fail"] = new List<Reward>()
        };

        Dictionary<string, string> condTexts = new Dictionary<string, string>
        {
            [quest.Conditions.AvailableForFinish[0].Id] = "击杀五十名黑色军团士兵",
            [quest.Conditions.AvailableForFinish[1].Id] = "上交十份黑色军团的狗牌"
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, condTexts, new Dictionary<string, string>
            {
                ["name"] = "Black Division",
                ["description"] = "这些也是，最好一个都不要放过。",
                ["note"] = Blank,
                ["startedMessageText"] = "这些也是，最好一个都不要放过。",
                ["successMessageText"] = "你······怎么会·····",
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, "Black Division");
    }

    // ==================== 217~221 赏金猎杀 ====================

    private void CreateLeafHuntQuests()
    {
        // 217~220 改档（Leaf.txt 12-04 版）：120000exp + 0.7 + 100000rub + 六技能各+5
        CreateLeafHuntQuest(Quest217Id, "Sanitar",
            "Leaf还有一份名单。士兵先生想要钱的话，要全都杀掉才行。\n首先是这个，大坏蛋。",
            "前往海岸线击杀Sanitar", new List<string> { "bossSanitar" }, location: LocIdShoreline);
        CreateLeafHuntQuest(Quest218Id, "Glukhar", "他拿枪指过Leaf。",
            "前往储备站击杀Glukhar", new List<string> { "bossGluhar" }, location: LocIdReserve);
        CreateLeafHuntQuest(Quest219Id, "Shturman", "Tina姐姐被他···\n······\n士兵先生没有听到刚才那句话。",
            "前往森林击杀Shturman", new List<string> { "bossKojaniy" }, location: LocIdWoods);
        CreateLeafHuntQuest(Quest220Id, "Reshala", "这个也杀掉。",
            "前往海关击杀Reshala", new List<string> { "bossBully" }, location: LocIdCustoms);
        // 221 Rouge 改档：+30突击步枪
        CreateLeafHuntQuest(Quest221Id, "Rouge", "······Leaf念累了。\n士兵先生自己看吧。",
            "前往灯塔或破冰船消灭五名游荡者", RogueRoles, 5.0, skillName: "Assault", skillPoints: 3000.0, includeBaseSkills: false);
    }

    private void CreateLeafHuntQuest(string q, string name, string description, string goalText,
        List<string> roles, double killCount = 1.0, string? skillName = null, double skillPoints = 0.0,
        bool includeBaseSkills = true, string? location = null)
    {
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest216Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                CounterCondition(LeafCondId(), 0, LeafCondId(), new List<QuestConditionCounterCondition>
                {
                    KillsSub(LeafCondId(), "Savage", null, 0.0, roles)
                }, killCount)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Type = QuestTypeEnum.Elimination;
        quest.Location = location ?? "any";
        quest.InstantComplete = false;
        var successRewards = new List<Reward>
        {
            ExpReward(LeafRewardId(), 120000.0),
            StandingReward(LeafRewardId(), TraderId, 0.7),
            ItemReward(LeafRewardId(), RubleTpl, 100000.0)
        };
        if (includeBaseSkills)
        {
            successRewards.Add(SkillReward(LeafRewardId(), "Strength", 500.0));
            successRewards.Add(SkillReward(LeafRewardId(), "Endurance", 500.0));
            successRewards.Add(SkillReward(LeafRewardId(), "MagDrills", 500.0));
            successRewards.Add(SkillReward(LeafRewardId(), "AimDrills", 500.0));
            successRewards.Add(SkillReward(LeafRewardId(), "Attention", 500.0));
            successRewards.Add(SkillReward(LeafRewardId(), "Search", 500.0));
        }
        quest.Rewards = new Dictionary<string, List<Reward>>
        {
            ["Started"] = new List<Reward>(),
            ["Success"] = successRewards,
            ["Fail"] = new List<Reward>()
        };
        if (!string.IsNullOrEmpty(skillName))
        {
            quest.Rewards["Success"].Add(SkillReward(LeafRewardId(), skillName!, skillPoints));
        }

        Dictionary<string, string> condTexts = new Dictionary<string, string>
        {
            [quest.Conditions.AvailableForFinish[0].Id] = goalText
        };

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, condTexts, new Dictionary<string, string>
            {
                ["name"] = name,
                ["description"] = description,
                ["note"] = Blank,
                ["startedMessageText"] = description,
                ["successMessageText"] = "······",
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, name);
    }

    // ==================== 222 ······（工厂找到1号与13号对话记录）====================

    private void CreateLeafQuest222()
    {
        string q = Quest222Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest216Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                // 文档 222 完成要求只有一条：在工厂找到1号和13号的对话记录。
                // 不再挂 CompletableItem：该条件无目标文案，客户端会回退显示条件裸 id；
                // f021 写入 CompletableItems 由章节二隐藏标记环 f014 负责，与本可见任务无关。
                FindItemCondition(LeafCondId(), 0, LeafNote2Tpl)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdFactoryDay;
        quest.Type = QuestTypeEnum.PickUp;
        // 普通可见找物品任务：对齐 Aster q34，InstantComplete=false，靠 FindItem 条件驱动完成，不接取即自动提交。
        quest.InstantComplete = false;
        quest.Rewards = new Dictionary<string, List<Reward>>
        {
            ["Started"] = new List<Reward>(),
            ["Success"] = new List<Reward>
            {
                ExpReward(LeafRewardId(), 80000.0),
                StandingReward(LeafRewardId(), TraderId, 0.1),
                ItemReward(LeafRewardId(), RubleTpl, 200000.0)
            },
            ["Fail"] = new List<Reward>()
        };

        Dictionary<string, string> condTexts = new Dictionary<string, string>
        {
            // 文档 353 行正文目标：「······前往工厂？」；括号内「在工厂找到1号和13号的对话记录后完成」是行动指引，不进游戏。
            [quest.Conditions.AvailableForFinish[0].Id] = "······前往工厂？"
        };

        string description = "······Leaf要你去一趟工厂。\n······\n士兵先生不要乱猜，Leaf没有在给你提示，只是想让你去那里看看。";

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, condTexts, new Dictionary<string, string>
            {
                ["name"] = "······",
                ["description"] = description,
                ["note"] = Blank,
                ["startedMessageText"] = description,
                ["successMessageText"] = "······",
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, "222 ······");
    }

    private void CreateLeafQuest224()
    {
        string q = Quest224Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                // 文档：完成 223 之后开启；源码/配置中暂无 223，按确认挂 222 完成之后开启。
                QuestStatusCondition(LeafCondId(), 0, Quest222Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                // 文档 224 完成要求：在森林找到1号和7号的对话记录2。
                FindItemCondition(LeafCondId(), 0, LeafRecord2Tpl)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdWoods;
        quest.Type = QuestTypeEnum.PickUp;
        quest.InstantComplete = false;
        quest.Rewards = new Dictionary<string, List<Reward>>
        {
            ["Started"] = new List<Reward>(),
            ["Success"] = new List<Reward>
            {
                ExpReward(LeafRewardId(), 80000.0),
                StandingReward(LeafRewardId(), TraderId, 0.1),
                ItemReward(LeafRewardId(), RubleTpl, 200000.0)
            },
            ["Fail"] = new List<Reward>()
        };

        Dictionary<string, string> condTexts = new Dictionary<string, string>
        {
            // 文档目标：「······前往森林？」；括号内「在森林找到1号和7号的对话记录后完成」是行动指引，不进游戏。
            [quest.Conditions.AvailableForFinish[0].Id] = "······前往森林？"
        };

        string description = "士兵先生要再去一次森林的小屋。\n······是士兵先生自己想去的。和Leaf没关系。";

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, condTexts, new Dictionary<string, string>
            {
                ["name"] = "······",
                ["description"] = description,
                ["note"] = Blank,
                ["startedMessageText"] = description,
                ["successMessageText"] = "······",
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, "224 ······");
    }

    // ==================== v2.3.0：223~235（Leaf.txt 12-04 版 538~836 行）====================

    private void CreateLeafQuests223To235()
    {
        // 223 决斗：Leaf 对话任务，完成 224 之后开启
        Quest q223 = NewDialogueQuest(Quest223Id, Quest223DialogueId, new List<QuestCondition>
        {
            QuestStatusCondition(LeafCondId(), 0, Quest224Id, QuestStatusEnum.Success)
        }, Quest223DoneVar);
        LogLeafQuestResult(CreateLeafDialogueQuestTexts(q223, "决斗"), "223 决斗");

        // 225 逃离：Leaf 对话任务，好感等级达到三级并且完成 q223 开启
        Quest q225 = NewDialogueQuest(Quest225Id, Quest225DialogueId, new List<QuestCondition>
        {
            TraderLoyaltyCondition(LeafCondId(), 0, TraderId, 3),
            QuestStatusCondition(LeafCondId(), 1, Quest223Id, QuestStatusEnum.Success)
        }, Quest225DoneVar);
        LogLeafQuestResult(CreateLeafDialogueQuestTexts(q225, "逃离"), "225 逃离");

        // 226/227（Skier 击杀与恶果对话）暂时下线：实机未能正常启动，待后续修复后按原样恢复。

        // 228 Kaban / 229 Kollontay / 230 Knight 组合 / 231 邪教徒祭司
        CreateLeafKillQuest23x(Quest228Id, "Kaban", "大胃袋。\n······\n是Lantern姐姐教Leaf这么叫的，士兵先生要是有问题就去找Lantern姐姐。",
            new List<string> { "在街区击杀Kaban。" },
            new List<List<QuestConditionCounterCondition>> { new() { KillsSub(LeafCondId(), "Savage", null, 0.0, BossKabanRoles) } }, 1.0,
            new List<(string, double)>
            {
                ("Strength", 500.0), ("Endurance", 500.0), ("MagDrills", 500.0),
                ("AimDrills", 500.0), ("Attention", 500.0), ("Search", 500.0),
                ("HMG", 3000.0)
            }, location: LocIdStreets);
        CreateLeafKillQuest23x(Quest229Id, "Kollontay", "Leaf看他不顺眼。",
            new List<string> { "在街区击杀Kollontay。" },
            new List<List<QuestConditionCounterCondition>> { new() { KillsSub(LeafCondId(), "Savage", null, 0.0, BossKollontayRoles) } }, 1.0,
            new List<(string, double)> { ("AimDrills", 1500.0), ("Attention", 1500.0), ("Search", 1500.0), ("Melee", 3000.0) }, location: LocIdStreets);
        CreateLeafKillQuest23x(Quest230Id, "Knight", "Lantern姐姐之前被他们追了三条街。\n讨厌的家伙。全都是因为Lantern姐姐心地善良他们才能活到现在的。",
            new List<string> { "击杀Knight。", "击杀Birdeye。", "击杀Big Pipe。" },
            new List<List<QuestConditionCounterCondition>>
            {
                new() { KillsSub(LeafCondId(), "Savage", null, 0.0, BossKnightRoles) },
                new() { KillsSub(LeafCondId(), "Savage", null, 0.0, BossBirdEyeRoles) },
                new() { KillsSub(LeafCondId(), "Savage", null, 0.0, BossBigPipeRoles) }
            }, 1.0,
            new List<(string, double)> { ("Throwing", 3000.0), ("Sniper", 3000.0), ("DMR", 3000.0), ("SMG", 3000.0), ("Assault", 2000.0) });
        CreateLeafKillQuest23x(Quest231Id, "Cultists", "Leaf没见过。\n但Cast姐姐说过他们是很坏很坏的人。",
            new List<string> { "击杀邪教徒祭司。" },
            new List<List<QuestConditionCounterCondition>> { new() { KillsSub(LeafCondId(), "Savage", null, 0.0, CultistPriestRoles) } }, 1.0,
            new List<(string, double)> { ("Perception", 3000.0), ("CovertMovement", 3000.0), ("Intellect", 3000.0), ("Melee", 2000.0) });

        // 232 链接：Lantern 对话任务。NotDisplayedQuest；v2.3.3 起 EntryPoint=InLobby（原版 12 个 InLobby 任务
        // 同款口径）——主界面消息中心出现 Lantern 的邀请访问消息（whileAvailableMessageText=「接电话。」），
        // 点击消息 → DialogStartData(LanternTraderId, InLobby, q232元素) → MainMenuShowOperation.ShowTraderDialogScreen
        // → ClientBackendDialogController.StartDialog 打开 q232 对话，由 LeafVisit 借壳渲染成 visit（背景图+音乐）。
        // 原先的 ViaRadio（藏身处无线电，原版 69a961df 同款）随本次改造弃用。
        // 文档原文「找到Lantern留下的字条并且完成q225之后开启」：
        // AFS=Quest(q225 Success)+CompletableItem(字条)——原版口径：CompletableItemRequirementsMet 只认 AFS 的
        // CompletableItem（字条被拾取上报后 profile.CompletableItems[字条]=true），且 AFS 含 Quest 条件时
        // QuestHelper 不会走空条件自动接取分支（即 v2.3.0 空 AFS 被直接 Started 的根因）。收敛层同条件补位。
        Quest q232 = NewLeafQuest(Quest232Id, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest225Id, QuestStatusEnum.Success),
                CompletableItemCondition(LeafCondId(), 1, LanternNoteTpl)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                GlobalVariableCondition(LeafCondId(), 0, Quest232DoneVar, 1.0, "==")
            },
            Fail = new List<QuestCondition>()
        });
        q232.Type = QuestTypeEnum.Completion;
        q232.Location = "any";
        q232.IsStoryQuest = false;
        // 12.24：对齐 q236 等后续 Lantern 对话任务——隐藏任务（不进任务面板，不触发普通任务接取/完成 UI），
        // 无线电对话元素 IsStart=true 同款，邀请走 InLobby 消息中心。
        q232.TraderId = new MongoId(LanternTraderId);
        q232.NotDisplayedQuest = true;
        q232.DialogueId = new MongoId(Quest232DialogueId);
        q232.MailSettings = new QuestMailSettings
        {
            IsEnabled = true,
            FromTraderId = new MongoId(LanternTraderId),
            // v2.3.3：InLobby=主界面消息中心邀请访问（原版 6902443b 等 12 个任务同款）；ViaRadio 已弃用
            EntryPoint = "InLobby",
            DialogueId = new MongoId(Quest232DialogueId),
            DialogueTraderId = new MongoId(LanternTraderId),
            // 主动呼叫信息（消息中心里 Lantern 的消息文本）
            WhileAvailableMessageText = "接电话。"
        };
        LogLeafQuestResult(_customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = q232,
            Locales = RadioQuestLocales(q232, "链接", "接电话。")
        }), "232 链接（Lantern 消息邀请访问）");

        // 233 逃离：Leaf 对话任务（交付血清）。v2.7.0 口径改为「q232 完成即可开启」：
        // AFS 仅 QuestStatus(q232 Success)，不再要求预先持有血清。无血清进入对话时两个交付选项由 needVar
        // 隐藏，只剩“离开”，可退出重进；拿到血清后下次进入即出现对应选项。
        // 选项可见性由收敛层维护的 SerumLegacyHeldVar / SerumType2HeldVar（Profile 变量）配合 needVar 判定；
        // handoverQuest/handoverCond 仍指向隐身门控任务（见下方 CreateGateQuest），只负责 HandoverItem 扣物。
        Quest q233 = NewLeafQuest(Quest233Id, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest232Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                GlobalVariableCondition(LeafCondId(), 1, Quest233DoneVar, 1.0, "==")
            },
            Fail = new List<QuestCondition>()
        });
        q233.Type = QuestTypeEnum.Completion;
        q233.Location = "any";
        q233.IsStoryQuest = false;
        q233.NotDisplayedQuest = true;
        q233.DialogueId = new MongoId(Quest233DialogueId);
        // v2.7.1：恢复 InLobby 邀请，对齐 q223/q225/q235 等正常 Leaf 对话任务：q233 可接取时消息中心显示邀请。
        // LeafVisit 访问对话自动跳转入口保留，作为另一条进入通道。
        q233.MailSettings = new QuestMailSettings
        {
            IsEnabled = true,
            FromTraderId = new MongoId(TraderId),
            EntryPoint = "InLobby",
            DialogueId = new MongoId(Quest233DialogueId),
            DialogueTraderId = new MongoId(TraderId),
            WhileAvailableMessageText = Quest233Id + " whileAvailableMessageText"
        };
        LogLeafQuestResult(CreateLeafDialogueQuestTexts(q233, "逃离"), "233 逃离（交付血清）");

        // 233 门控（隐身 ×2）：每条只认一种血清，供 q233 对话选项按物品精确出选项
        CreateGateQuest(Q233GateLegacyQuestId, Q233GateLegacyCondId, SerumLegacyTpl, "233 门控·破碎者的遗产");
        CreateGateQuest(Q233GateType2QuestId, Q233GateType2CondId, SerumType2Tpl, "233 门控·2型血清");

        // 234 清理：完成 q233 后开启；实验室击杀八个任意目标
        Quest q234 = NewLeafQuest(Quest234Id, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest233Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                CounterCondition(LeafCondId(), 0, LeafCondId(), new List<QuestConditionCounterCondition>
                {
                    // Any 目标 + 空角色列表 = 任意目标（含 PMC/Scav/BOSS/邪教徒）
                    KillsSub(LeafCondId(), "Any", null, 0.0),
                    LocationSub(LeafCondId(), "laboratory", "laboratory_dark", "laboratory_event")
                }, 8.0)
            },
            Fail = new List<QuestCondition>()
        });
        q234.Type = QuestTypeEnum.Elimination;
        q234.Location = LocIdLaboratory;
        q234.Image = LeafQuestImage234;
        q234.InstantComplete = false;
        q234.Rewards = new Dictionary<string, List<Reward>>
        {
            ["Started"] = new List<Reward>(),
            ["Success"] = new List<Reward>
            {
                ExpReward(LeafRewardId(), 10000.0),
                StandingReward(LeafRewardId(), TraderId, 0.1)
            },
            ["Fail"] = new List<Reward>()
        };
        LogLeafQuestResult(_customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = q234,
            Locales = LeafQuestLocales(q234,
                new Dictionary<string, string> { [(string)q234.Conditions.AvailableForFinish[0].Id] = "在实验室击杀八个任意目标。" },
                new Dictionary<string, string>
                {
                    ["name"] = "清理",
                    ["description"] = "（Leaf在你注视下慢慢的睡着了，去周边清理一下吧，确保她的安全）",
                    ["note"] = Blank,
                    ["startedMessageText"] = "（Leaf在你注视下慢慢的睡着了，去周边清理一下吧，确保她的安全）",
                    ["successMessageText"] = "（清理完成了，回去看看Leaf的情况吧。）",
                    ["failMessageText"] = Blank,
                    ["acceptPlayerMessage"] = Blank,
                    ["declinePlayerMessage"] = Blank,
                    ["completePlayerMessage"] = Blank,
                    ["changeQuestMessageText"] = Blank
                })
        }), "234 清理");

        // 235 海边的回响：Leaf 对话任务，完成 q234 开启
        Quest q235 = NewDialogueQuest(Quest235Id, Quest235DialogueId, new List<QuestCondition>
        {
            QuestStatusCondition(LeafCondId(), 0, Quest234Id, QuestStatusEnum.Success)
        }, Quest235DoneVar);
        LogLeafQuestResult(CreateLeafDialogueQuestTexts(q235, "海边的回响"), "235 海边的回响");
    }

    /// <summary>228~231 击杀任务骨架：180000exp + 0.7 + 200000rub + 指定技能奖励</summary>
    private void CreateLeafKillQuest23x(string q, string name, string description,
        List<string> goalTexts, List<List<QuestConditionCounterCondition>> killGroups, double count,
        List<(string Skill, double Points)> skills, string? location = null)
    {
        // 每个击杀目标 = 一个独立 CounterCreator（AFF 之间是 AND）。
        // 同一 Counter 内放多个 Kills 子条件是「任一匹配即计数」的 OR/累计语义，
        // 且客户端任务面板只渲染该 Counter 的第一条目标——q230 三个 boss 必须拆成三个 Counter。
        List<QuestCondition> finishConditions = new List<QuestCondition>();
        Dictionary<string, string> condTexts = new Dictionary<string, string>();
        for (int g = 0; g < killGroups.Count; g++)
        {
            string condId = LeafCondId();
            string counterId = LeafCondId();
            List<QuestConditionCounterCondition> subs = killGroups[g];
            finishConditions.Add(CounterCondition(condId, g, counterId, subs, count));

            string goalText = g < goalTexts.Count ? goalTexts[g] : goalTexts[goalTexts.Count - 1];
            // 主条件 id 与 Kills 子条件 id 都挂同一文本，兼容客户端两种查找键。
            condTexts[condId] = goalText;
            foreach (QuestConditionCounterCondition sub in subs)
            {
                condTexts[(string)sub.Id] = goalText;
            }
        }

        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            // 226-231 任务全部在完成 q225 之后开启
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest225Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = finishConditions,
            Fail = new List<QuestCondition>()
        });
        quest.Type = QuestTypeEnum.Elimination;
        quest.Location = location ?? "any";
        quest.InstantComplete = false;
        List<Reward> rewards = new List<Reward>
        {
            ExpReward(LeafRewardId(), 180000.0),
            StandingReward(LeafRewardId(), TraderId, 0.7),
            ItemReward(LeafRewardId(), RubleTpl, 200000.0)
        };
        foreach ((string skill, double points) in skills)
        {
            rewards.Add(SkillReward(LeafRewardId(), skill, points));
        }
        quest.Rewards = new Dictionary<string, List<Reward>>
        {
            ["Started"] = new List<Reward>(),
            ["Success"] = rewards,
            ["Fail"] = new List<Reward>()
        };

        // 目标文本已在上方按每个独立 Counter 的主/子条件 id 落地（q230 三条目标 = 三个 Counter）。

        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, condTexts, new Dictionary<string, string>
            {
                ["name"] = name,
                ["description"] = description,
                ["note"] = Blank,
                ["startedMessageText"] = description,
                ["successMessageText"] = "······",
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            })
        });
        LogLeafQuestResult(result, name);
    }

    /// <summary>无线电对话任务的文本（name / startedMessage / whileAvailable / 无条件文本）</summary>
    private Dictionary<string, Dictionary<string, string>> RadioQuestLocales(Quest quest, string name, string whileAvailable)
    {
        string q = (string)quest.Id;
        Dictionary<string, Dictionary<string, string>> locales = LeafQuestLocales(quest,
            new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = name,
                ["description"] = Blank,
                ["note"] = Blank,
                // 开始邮件改为空文本：任务归属是 Leaf，原版管线会把开始邮件发进 Leaf 聊天，
                // 带文字会出现「Leaf 发接电话」的串台观感；邀请入口（whileAvailableMessageText）不受影响。
                ["startedMessageText"] = Blank,
                ["successMessageText"] = Blank,
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            });
        foreach (string lang in locales.Keys.ToList())
        {
            locales[lang][q + " whileAvailableMessageText"] = whileAvailable;
        }
        return locales;
    }

    /// <summary>对话任务通用文本（含 whileAvailable 置空，对齐 211/216）</summary>
    private CreateQuestResult CreateLeafDialogueQuestTexts(Quest quest, string name)
    {
        string q = (string)quest.Id;
        Dictionary<string, Dictionary<string, string>> locales = LeafQuestLocales(quest,
            new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = name,
                ["description"] = Blank,
                ["note"] = Blank,
                ["startedMessageText"] = Blank,
                ["successMessageText"] = Blank,
                ["failMessageText"] = Blank,
                ["acceptPlayerMessage"] = Blank,
                ["declinePlayerMessage"] = Blank,
                ["completePlayerMessage"] = Blank,
                ["changeQuestMessageText"] = Blank
            });
        foreach (string lang in locales.Keys.ToList())
        {
            locales[lang][q + " whileAvailableMessageText"] = Blank;
        }
        return _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = locales
        });
    }

    /// <summary>
    /// q233 血清门控任务（隐身）：NotDisplayed 隐藏、不参与完成链，AFF 仅一条单目标交付条件。
    /// 收敛层恒置 Started（Mod.QuestSync），客户端对话系统按库存实时评估该条件来显示/隐藏交付选项。
    /// </summary>
    private void CreateGateQuest(string questId, string condId, string itemTpl, string label)
    {
        Quest gate = NewLeafQuest(questId, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>(),
            AvailableForFinish = new List<QuestCondition>
            {
                HandoverCondition(condId, 0, new List<string> { itemTpl }, 1.0, false)
            },
            Fail = new List<QuestCondition>()
        });
        gate.Type = QuestTypeEnum.Completion;
        gate.Location = "any";
        gate.IsStoryQuest = false;
        gate.NotDisplayedQuest = true;
        LogLeafQuestResult(CreateLeafDialogueQuestTexts(gate, label), label + "（隐身门控）");
    }

    private Quest NewLeafQuest(string q, QuestConditionTypes conditions)
    {
        return new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = conditions,
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = LeafQuestImage,
            Type = (QuestTypeEnum)0,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "",
            Rewards = new Dictionary<string, List<Reward>>
            {
                ["Started"] = new List<Reward>(),
                ["Success"] = new List<Reward>(),
                ["Fail"] = new List<Reward>()
            },
            Status = QuestStatusEnum.AvailableForStart,
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
    }

    /// <summary>
    /// 任务文本：conditionTexts 的 key 就是条件 id；texts 的 key 是 name/description/note/... 字段名。
    /// 与 Aster 同一套机制：代码只给结构与中文兜底，tasks_config.json 覆盖文案与奖励，
    /// data/locales/&lt;lang&gt;.json 再按语言覆盖（缺键回落中文主档）。
    /// </summary>
    private static string? QuestNoteId(Quest quest, string slot)
    {
        if (quest.Notes != null && quest.Notes.TryGetValue(slot, out object? value))
        {
            return value as string;
        }
        return null;
    }

    private Dictionary<string, Dictionary<string, string>> LeafQuestLocales(
        Quest quest, Dictionary<string, string> conditionTexts, Dictionary<string, string> texts)
    {
        string q = (string)quest.Id;
        string key = LeafQuestKey(q);

        MergeQuestTextsFromConfig(key, texts, QuestNoteId(quest, "Started"), QuestNoteId(quest, "Success"));
        ApplyCondTextsFromConfig(key, quest, conditionTexts);
        ApplyRewardsFromConfig(key, quest);
        ApplyImageFromConfig(key, quest);

        Dictionary<string, string> ch = new Dictionary<string, string>();
        foreach (KeyValuePair<string, string> kv in texts)
        {
            // 已经带限定前缀的键（章节笔记 "<noteId> questNoteText" 这类）必须原样写入：
            // Aster 就是把它们写进 locale 原文键，客户端按笔记 id 直接取，多加任务 id 会变成找不到的原始键。
            if (kv.Key.Contains(' '))
            {
                ch[kv.Key] = kv.Value;
            }
            else
            {
                ch[q + " " + kv.Key] = kv.Value;
            }
        }
        foreach (KeyValuePair<string, string> kv in conditionTexts)
        {
            ch[kv.Key] = kv.Value;
        }
        Dictionary<string, string> en = new Dictionary<string, string>(ch);
        Dictionary<string, string> ru = new Dictionary<string, string>(ch);
        Dictionary<string, Dictionary<string, string>> locales = new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = en,
            ["ch"] = ch,
            ["ru"] = ru
        };
        ApplyQuestLocaleOverrides(key, q, locales);
        // 2027-01-01 全语言兜底：客户端按整包语言加载 locale，缺失键会直接显示文本 id。
        // 没有专属翻译的语言一律补 en 底稿（ApplyQuestLocaleOverrides 之后 en 已是 en 文件覆盖
        // 或中文回落的结果），保证未支持语言至少显示英文而不是原始键。
        Dictionary<string, string> enBase = locales.TryGetValue("en", out Dictionary<string, string>? enDict) && enDict != null ? enDict : ch;
        foreach (string lang in _localeTable.Global.Keys.ToList())
        {
            if (locales.ContainsKey(lang) || lang.Equals("ch", StringComparison.OrdinalIgnoreCase) || lang.Equals("zh", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            locales[lang] = new Dictionary<string, string>(enBase);
        }
        return locales;
    }

    private void LogLeafQuestResult(CreateQuestResult result, string label)
    {
        if (result.Success)
        {
            QuestCreated("[Leaf] 任务已注册: " + label + " (" + (string)result.QuestId + ")");
        }
        else
        {
            _logger.Error("[Leaf] 任务注册失败: " + label + " -> " + string.Join("; ", result.Errors ?? new List<string>()));
        }
    }

    // ==================== 条件 ====================

    private static QuestCondition QuestStatusCondition(string id, int index, string targetQuestId, params QuestStatusEnum[] statuses)
    {
        return new QuestCondition
        {
            Id = new MongoId(id),
            Index = index,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            Value = 1.0,
            Type = "Quest",
            Target = new ListOrT<string>(null, targetQuestId),
            Status = new HashSet<QuestStatusEnum>(statuses),
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = true,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "Quest",
            CompleteInSeconds = 0.0,
            IsNotGroupProgress = false,
            Properties = new QuestConditionProperties
            {
                Index = index,
                DynamicLocale = false,
                VisibilityConditions = new List<object>(),
                GlobalQuestCounterId = "",
                ParentId = ""
            }
        };
    }

    private static QuestCondition CompletableItemCondition(string id, int index, string targetTpl)
    {
        return new QuestCondition
        {
            Id = new MongoId(id),
            Index = index,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            Value = 1.0,
            Target = new ListOrT<string>(null, targetTpl),
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = true,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "CompletableItem",
            IsCompleted = true,
            CompleteInSeconds = 0.0,
            IsNotGroupProgress = false,
            Properties = new QuestConditionProperties
            {
                Index = index,
                DynamicLocale = false,
                VisibilityConditions = new List<object>(),
                GlobalQuestCounterId = "",
                ParentId = ""
            }
        };
    }

    /// <summary>FindItem 条件（照原生 68d96e13 的 FindItem 字条目标登记）：战局内找到该物品</summary>
    private static QuestCondition FindItemCondition(string id, int index, string targetTpl)
    {
        return FindItemCondition(id, index, new List<string> { targetTpl }, 1.0);
    }

    /// <summary>FindItem 多目标版本：value 表示这些目标合计需要找到的数量（例如三盘不同录像带合计 3）</summary>
    private static QuestCondition FindItemCondition(string id, int index, List<string> targetTpls, double value = 1.0)
    {
        return new QuestCondition
        {
            Id = new MongoId(id),
            Index = index,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            Value = value,
            // 原生 FindItem 的 target 是数组（CompletableItem/Quest 才是标量）；写成标量客户端会按 string[] 反序列化直接崩。
            Target = new ListOrT<string>(new List<string>(targetTpls), null),
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = true,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "FindItem",
            OnlyFoundInRaid = false,
            CountInRaid = false,
            IncludeEquipment = true,
            DogtagLevel = 0,
            MaxDurability = 100.0,
            MinDurability = 0.0,
            IsEncoded = false,
            CompleteInSeconds = 0.0,
            IsNotGroupProgress = false,
            Properties = new QuestConditionProperties
            {
                Index = index,
                DynamicLocale = false,
                VisibilityConditions = new List<object>(),
                GlobalQuestCounterId = "",
                ParentId = ""
            }
        };
    }

    private static QuestCondition TraderLoyaltyCondition(string id, int index, string traderId, int loyaltyLevel)
    {
        return new QuestCondition
        {
            Id = new MongoId(id),
            Index = index,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            Value = loyaltyLevel,
            CompareMethod = ">=",
            Type = null,
            Target = new ListOrT<string>(null, traderId),
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = true,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "TraderLoyalty",
            CompleteInSeconds = 0.0,
            IsNotGroupProgress = false,
            Properties = new QuestConditionProperties
            {
                Index = index,
                DynamicLocale = false,
                VisibilityConditions = new List<object>(),
                GlobalQuestCounterId = "",
                ParentId = ""
            }
        };
    }

    private static QuestCondition CounterCondition(string id, int index, string counterId,
        List<QuestConditionCounterCondition> subs, double value, string type = "Completion")
    {
        return new QuestCondition
        {
            Id = new MongoId(id),
            Index = index,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            Value = value,
            Type = type,
            Counter = new QuestConditionCounter { Id = counterId, Conditions = subs },
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = true,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "CounterCreator",
            CompleteInSeconds = 0.0,
            IsNotGroupProgress = false,
            Properties = new QuestConditionProperties
            {
                Index = index,
                DynamicLocale = false,
                VisibilityConditions = new List<object>(),
                GlobalQuestCounterId = "",
                ParentId = ""
            }
        };
    }

    private static QuestCondition HandoverCondition(string id, int index, List<string> targets, double value, bool onlyFoundInRaid)
    {
        return new QuestCondition
        {
            Id = new MongoId(id),
            Index = index,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            Value = value,
            Type = "HandoverItem",
            Target = new ListOrT<string>(targets, null),
            OnlyFoundInRaid = onlyFoundInRaid,
            IncludeEquipment = true,
            DogtagLevel = 0,
            MinDurability = 0.0,
            MaxDurability = 100.0,
            IsEncoded = false,
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = true,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "HandoverItem",
            CompleteInSeconds = 0.0,
            IsNotGroupProgress = false,
            Properties = new QuestConditionProperties
            {
                Index = index,
                DynamicLocale = false,
                VisibilityConditions = new List<object>(),
                GlobalQuestCounterId = "",
                ParentId = ""
            }
        };
    }

    private static QuestCondition GlobalVariableCondition(string id, int index, string variableId, double value, string compareMethod)
    {
        return new QuestCondition
        {
            Id = new MongoId(id),
            Index = index,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            Value = value,
            CompareMethod = compareMethod,
            Type = null,
            Target = new ListOrT<string>(null, variableId),
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = true,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "GlobalVariableValue",
            CompleteInSeconds = 0.0,
            IsNotGroupProgress = false,
            Properties = new QuestConditionProperties
            {
                Index = index,
                DynamicLocale = false,
                VisibilityConditions = new List<object>(),
                GlobalQuestCounterId = "",
                ParentId = ""
            }
        };
    }

    private static QuestConditionCounterCondition KillsSub(string id, string target, HashSet<string>? weapons,
        double minDistance, List<string>? savageRoles = null)
    {
        return new QuestConditionCounterCondition
        {
            Id = new MongoId(id),
            DynamicLocale = false,
            Target = new ListOrT<string>(null, target),
            CompareMethod = ">=",
            Value = 0,
            Weapon = weapons ?? new HashSet<string>(),
            Distance = new CounterConditionDistance
            {
                Value = minDistance,
                CompareMethod = ">="
            },
            WeaponModsInclusive = new List<List<string>>(),
            WeaponModsExclusive = new List<List<string>>(),
            EnemyEquipmentInclusive = new List<List<string>>(),
            EnemyEquipmentExclusive = new List<List<string>>(),
            WeaponCaliber = new List<string>(),
            SavageRole = savageRoles ?? new List<string>(),
            BodyPart = new List<string>(),
            Daytime = new DaytimeCounter
            {
                From = 0,
                To = 0
            },
            ConditionType = "Kills",
            EnemyHealthEffects = new List<EnemyHealthEffect>(),
            EnemyHealthBuffs = new List<string>(),
            ResetOnSessionEnd = false
        };
    }

    private static QuestConditionCounterCondition ExitStatusSub(string id, params string[] statuses)
    {
        return new QuestConditionCounterCondition
        {
            Id = new MongoId(id),
            DynamicLocale = false,
            Status = statuses.ToList(),
            ConditionType = "ExitStatus"
        };
    }

    private static QuestConditionCounterCondition LocationSub(string id, params string[] locationIds)
    {
        return new QuestConditionCounterCondition
        {
            Id = new MongoId(id),
            DynamicLocale = false,
            Target = new ListOrT<string>(new List<string>(locationIds), null),
            ConditionType = "Location"
        };
    }

    // ==================== 奖励 ====================

    private static Reward ExpReward(string id, double exp)
    {
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.Experience,
            Value = exp,
            Unknown = false,
            GameMode = new List<string>(),
            IllustrationConfig = new IllustrationConfig { Image = "", BigImage = "", IsBigImage = false },
            IsHidden = false,
            IsImportant = false
        };
    }

    private static Reward StandingReward(string id, string traderId, double value)
    {
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.TraderStanding,
            Value = value,
            Target = traderId,
            Unknown = false,
            GameMode = new List<string>(),
            IllustrationConfig = new IllustrationConfig { Image = "", BigImage = "", IsBigImage = false },
            IsHidden = false,
            IsImportant = false
        };
    }

    private static Reward SkillReward(string id, string skillName, double points)
    {
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.Skill,
            Value = points,
            Target = skillName,
            Unknown = false,
            GameMode = new List<string>(),
            IllustrationConfig = new IllustrationConfig { Image = "", BigImage = "", IsBigImage = false },
            IsHidden = false,
            IsImportant = false
        };
    }

    private static Reward ItemReward(string id, string template, double count)
    {
        var items = new List<Item>
        {
            new Item
            {
                Id = new MongoId(id),
                Template = new MongoId(template),
                Upd = new Upd { StackObjectsCount = count }
            }
        };
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.Item,
            Value = count,
            Target = id,
            Items = items,
            Unknown = false,
            FindInRaid = false,
            GameMode = new List<string>(),
            IllustrationConfig = new IllustrationConfig { Image = "", BigImage = "", IsBigImage = false },
            IsHidden = false,
            IsImportant = false,
            IsDeliverByMail = true
        };
    }

    // ==================== 任务图片 ====================

    /// <summary>扫描 data/questimages/ 注册为 /files/quest/icon/leaf/&lt;文件名小写&gt;</summary>
    private void RegisterLeafQuestImages(string modFolder)
    {
        string dir = IoPath.Combine(modFolder, "data", "questimages");
        if (!Directory.Exists(dir))
        {
            _logger.Warning("[Leaf] data/questimages 不存在，任务图片全部使用默认图");
            return;
        }
        int count = 0;
        foreach (string file in Directory.EnumerateFiles(dir))
        {
            string ext = IoPath.GetExtension(file).ToLowerInvariant();
            if (ext != ".jpg" && ext != ".jpeg" && ext != ".png")
            {
                continue;
            }
            string name = IoPath.GetFileNameWithoutExtension(file).ToLowerInvariant();
            _imageRouter.AddRoute("/files/quest/icon/leaf/" + name, file);
            count++;
        }
        Detail("[Leaf] 已注册 " + count + " 张任务图片（data/questimages）");
    }
}





