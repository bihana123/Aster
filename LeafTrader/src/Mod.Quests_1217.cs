using System;
using System.Collections.Generic;
using System.Linq;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Utils.Json;

namespace LeafTrader;

/// <summary>
/// 12.17 版 Leaf.txt 增量实装：q235.5~q249、章节一阶段7/8、章节二阶段5/6、6 类新任务物品。
/// 文本一律由 tasks_config.json / items_quest.json 覆盖（见 LeafQuestKey / LeafItemLocales），代码里只保留兜底。
/// </summary>
public partial class LeafTraderLoad
{
    // ==================== 任务 id（f060~f071）====================
    private const string Quest2355Id = LeafIdPrefix + "060";   // 食物
    private const string Quest236Id = LeafIdPrefix + "061";    // 谎言（Lantern 对话）
    private const string Quest237Id = LeafIdPrefix + "062";    // 豪宅（灯塔击杀5）
    private const string Quest238Id = LeafIdPrefix + "063";    // 大冒险（Leaf 对话）
    private const string Quest239Id = LeafIdPrefix + "064";    // 超级商场
    private const string Quest240Id = LeafIdPrefix + "065";    // 新衣（Leaf 对话）
    private const string Quest2401Id = LeafIdPrefix + "066";   // 喝大酒
    private const string Quest2402Id = LeafIdPrefix + "067";   // 喝饮料
    private const string Quest241Id = LeafIdPrefix + "068";    // 真相（Lantern 对话）
    private const string Quest242Id = LeafIdPrefix + "069";    // 电影院
    private const string Quest243Id = LeafIdPrefix + "06a";    // 死者（Leaf 对话）
    private const string Quest2435Id = LeafIdPrefix + "06b";   // 火车（普通撤离任务：灯塔装甲列车）
    private const string Quest244Id = LeafIdPrefix + "06c";    // 抉择（Lantern 对话）
    private const string Quest245Id = LeafIdPrefix + "06d";    // 灯火
    private const string Quest246Id = LeafIdPrefix + "06e";    // 抉择（Leaf 对话）
    private const string Quest247Id = LeafIdPrefix + "06f";    // 燃料
    private const string Quest248Id = LeafIdPrefix + "070";    // 彼岸（Leaf 对话）
    private const string Quest249Id = LeafIdPrefix + "071";    // 暮生羽蝶，破碎流火

    // ==================== 阶段 id（f072~f075）+ 笔记（f076~f079）====================
    internal const string Stage7QuestId = LeafIdPrefix + "072";  // 章节一 阶段7：血清 + Lantern 字条
    private const string Stage8QuestId = LeafIdPrefix + "073";  // 章节一 阶段8：二选一结局
    private const string Chapter2Stage5QuestId = LeafIdPrefix + "074";
    private const string Chapter2Stage6QuestId = LeafIdPrefix + "075";
    private const string ChapterNote7Id = LeafIdPrefix + "076";
    private const string ChapterNote8Id = LeafIdPrefix + "077";
    private const string Chapter2Note5Id = LeafIdPrefix + "078";
    private const string Chapter2Note6Id = LeafIdPrefix + "079";
    // 12.24 版新增：章节二阶段7（救出骑士 = Aster q37）+ 章节二笔记7 + 渊海歌（Leaf 对话任务，完美结局后日谈）
    private const string Chapter2Stage7QuestId = LeafIdPrefix + "07a";
    private const string Chapter2Note7Id = LeafIdPrefix + "07b";
    private const string Quest261SeaId = LeafIdPrefix + "07c";
    private const string Quest264Id = LeafIdPrefix + "07d";    // 264 般若（q248 留在船上 + Aster q40 春日 后开启）

    // ==================== 对话完成变量（f080~f088）====================
    private const string Quest236DoneVar = LeafIdPrefix + "080";
    private const string Quest238DoneVar = LeafIdPrefix + "081";
    private const string Quest240DoneVar = LeafIdPrefix + "082";
    private const string Quest241DoneVar = LeafIdPrefix + "083";
    private const string Quest243DoneVar = LeafIdPrefix + "084";
    private const string Quest244DoneVar = LeafIdPrefix + "086";
    private const string Quest246DoneVar = LeafIdPrefix + "087";
    private const string Quest248DoneVar = LeafIdPrefix + "088";
    private const string Quest264DoneVar = LeafIdPrefix + "08a";

    // ==================== 剧情 flag（f090~f098，Profile 域）====================
    /// <summary>q241 誓言：1=我发誓（Lantern 重伤，活着）/ 2=我不敢保证（Lantern 死亡）</summary>
    private const string FlagOathVar = LeafIdPrefix + "090";
    /// <summary>q243 选过「我也是Leaf的家人」=1 → q246 才会出现「转身」选项</summary>
    private const string FlagFamilyVar = LeafIdPrefix + "091";
    /// <summary>q246 选过「转身离开」=1 → 解锁 q247 燃料</summary>
    private const string FlagTurnVar = LeafIdPrefix + "092";
    /// <summary>q246「原地」=1 / q248「下船」=2（二者都解锁 q249；留在船上不置位）</summary>
    private const string FlagFinalPathVar = LeafIdPrefix + "093";
    /// <summary>q233 把「破碎者的遗产」交给 Leaf =1 → q243 才能出现 3-2 分支</summary>
    private const string FlagSerumLegacyVar = LeafIdPrefix + "094";
    /// <summary>q241 话题 1~3 已问过（各置 1，选项置 0 → 问过即消失）</summary>
    private const string FlagTopic1Var = LeafIdPrefix + "095";
    private const string FlagTopic2Var = LeafIdPrefix + "096";
    private const string FlagTopic3Var = LeafIdPrefix + "097";
    /// <summary>q238 上一轮选择：1=真心话 / 2=大冒险（决定下一轮选项顺序）</summary>
    private const string FlagDareLastVar = LeafIdPrefix + "098";
    /// <summary>章节一结局落定（留在船上 or 完成 q249）=1 → 阶段8 完成</summary>
    private const string FlagChapter1EndVar = LeafIdPrefix + "099";

    /// <summary>Aster 任务 q40「春日」（q264 般若 的跨 mod 前置）</summary>
    private const string AsterQuest40Id = "65a000000000000000000434";

    // ==================== 新任务物品 tpl（f0a1~f0a5、f0a8）====================
    internal const string Serum4Tpl = LeafIdPrefix + "0a1";      // 4型血清
    private const string VideoTapeTpl = LeafIdPrefix + "0a2";   // 《利兹与青鸟》录像带
    private const string VideoTape2Tpl = LeafIdPrefix + "0a6";  // 《银翼杀手2049》录像带
    private const string VideoTape3Tpl = LeafIdPrefix + "0a7";  // 《机器人之梦》录像带
    private const string SafeCaseTpl = LeafIdPrefix + "0a3";    // Linna 安全箱
    private const string LanternNote2Tpl = LeafIdPrefix + "0a4"; // Lantern 写下的字条
    private const string FuelCanTpl = LeafIdPrefix + "0a5";     // 特殊燃料桶
    private const string LeafUnknownNoteTpl = LeafIdPrefix + "0a8"; // 不知谁写下的字条

    private const string UnknownNoteText =
        "我不知道这傻子临死前写的到底是个什么玩意。\n" +
        "但我把谜题解开了。灯塔，海岸线，破冰船，中心区，迷宫。我不知道到底是什么意思，但反正我解开了，后面你爱干嘛干嘛，找到之后估计还得找个专门的医疗站给它合成了，我不管了，你他妈爱怎么浪费时间浪费时间去吧。\n" +
        "对，就是你，戈尔乔夫，老子写给你就是让你别他妈忘了的，这单结了赶紧把欠的钱连本带息给我付清了。";

    // Lantern 字条2 正文兜底（Leaf.txt 12.17 版 306~322 行；中文主档以 items_quest.json 的 notePage1 为准）
    private const string LanternNote2Text =
        "我被骗了。\n" +
        "名单是假的，你没办法和Leaf正常过安检。\n" +
        "但你别急，通行证到手了，我认识一些一直在暗中偷渡保护平民撤离的人，在森林的一条暗湖对面，对岸的人和我有过命的交情，只要把Leaf送到他们手里，他们就算拼了命也会把你们安全送出去，你大可放心，和这座城市里的那些商人相比，这些人根本就是佛祖在世。拿好我的对讲机，到地方了他们会联系你。\n" +
        "但是，就算是走私也需要通行证，绕不过去的，所以你必须得把两张通行证都完好无损的交给他们。这东西可不是随便就能找到的，我和Leaf一起谋划了这么多年才拿到两张证，你个傻大个子别给我弄坏了。\n" +
        "我偷了一条船停到了边境的河边，但没什么油了，这东西也不是随便什么油都能用，森林的地堡里应该能找到一桶。到时候你就直接开船往前走，见到湖泊就安全了，自然会有人接应你的。\n" +
        "······我不知道这张字条还能不能安全的送到你手里。\n" +
        "如果我出了什么意外，你一定要保护好Leaf。\n" +
        "要是让Leaf受到一点伤害，我做鬼都不会放过你的，等到哪天晚上十二点你睡觉的时候，Lantern大人的鬼魂一定会给你吓出终身阴影，让你下半辈子再也下不了床只能混吃等死。\n" +
        "······\n" +
        "你知道，我去找过那些商人，士兵，军人，雇佣兵，武装起来的平民，警察。所有我能想到的人。在得知了有关无名者的真相之后，我全都去找过。\n" +
        "但没有人愿意相信我们的话语，也没有人愿意加入我们。即使有寥寥几个，也不是被杀就是彻底闭口不言。\n" +
        "过了这么多年，在这座城市里的人不是早已死去，就是彻底迷失了自我。\n" +
        "······\n" +
        "我很高兴能再遇见一个像你这样的人。\n" +
        "\n" +
        "再见了，雇佣兵。\n" +
        "到了外面之后，记的多帮我炫几口好吃的。";

    // ==================== 原版基底 ====================
    private const string FoodCategoryId = "5448e8d04bdc2ddf718b4569";   // 食物（tushonka 父类）
    private const string VideoTapeBaseTpl = "62a09e974f842e1bd12da3f0"; // 《天雷地火》录像带
    private const string SafeCaseBaseTpl = "5910922b86f7747d96753483";  // 碳纤维手提箱（药剂师任务同款）
    private const string FuelCanBaseTpl = "5d1b371186f774253763a656";  // 野营燃料桶
    private const string VodkaTpl = "5d40407c86f774318526545a";        // Tarkovskaya 伏特加
    private const string WhiskeyTpl = "5d403f9186f7743cac3f229b";      // Dan Jackiel 威士忌
    private const string MoonshineTpl = "5d1b376e86f774252519444e";    // 凶狠跑刀崽私酒
    private const string BeerTpl = "62a09f32621468534a797acb";         // Pevko 淡啤酒
    private const string VitaJuiceTpl = "57513fcc24597720a31c09a6";    // Vita 果汁
    private const string AppleJuiceTpl = "57513f07245977207e26a311";   // 苹果汁
    private const string GrapefruitJuiceTpl = "57513f9324597720a7128161"; // 西柚汁

    // 地图 id（必须与 locations\*\base.json 的 Id 字段原样大小写一致；客户端 Location 计数器按它比对）
    private const string MapLighthouse = "Lighthouse";
    private const string MapReserve = "RezervBase";
    private const string MapCustoms = "bigmap";
    private const string MapInterchange = "Interchange";
    private const string MapWoods = "Woods";
    private const string MapShoreline = "Shoreline";
    private const string MapStreets = "TarkovStreets";
    private const string MapLaboratory = "laboratory";
    private const string MapFactoryDay = "factory4_day";
    private const string MapSandbox = "Sandbox";

    // quest.Location 字段的原版口径：地图 MongoId（击杀条件里的 Location 子条件才用上面的地图 key）
    private const string LocIdFactoryDay = "55f2d3fd4bdc2d5f408b4567";
    private const string LocIdCustoms = "56f40101d2720b2a4d8b45d6";
    private const string LocIdWoods = "5704e3c2d2720bac5b8b4567";
    private const string LocIdLighthouse = "5704e4dad2720bb55b8b4567";
    private const string LocIdShoreline = "5704e554d2720bac5b8b456e";
    private const string LocIdReserve = "5704e5fad2720bc05b8b4567";
    private const string LocIdStreets = "5714dc692459777137212e12";
    private const string LocIdLaboratory = "5b0fc42d86f7744a585f9105";
    private const string LocIdSandbox = "653e6760052c01c1c805532f";

    // 灯塔装甲列车撤离点（base.json exits[0].Name）
    private const string LighthouseTrainExit = "EXFIL_Train";
    // 立交桥大甩卖三店区域（quests.json 5ae448e5 同款 target）
    private const string ZoneTrendShop = "place_SALE_03_TREND";
    private const string ZoneDinoShop = "place_SALE_03_DINO";
    private const string ZoneTopBrandShop = "place_SALE_03_TOPBRAND";

    /// <summary>跨 mod 引用：Aster 的「实验员的笔记」（q244 / 章节二阶段5 前置，找到物品即可）</summary>
    private const string AsterExperimenterNoteTpl = "65a000000000000000000302";

    // 12.17 增量总入口（由 CreateLeafQuestContent 调用）
    private void CreateLeafContent1217()
    {
        CreateLeafItems1217();
        CreateLeafQuests1217();
        InjectLeafSpawns1217();
    }

    /// <summary>新任务物品的固定刷点（坐标来自 Leaf.txt 12.17 版）</summary>
    private void InjectLeafSpawns1217()
    {
        Location? lab = GetLeafLocationForSpawn("laboratory", "Laboratory");
        if (lab != null)
        {
            InjectLeafSpawnsInto(lab, "实验室", new List<LeafSpawnSpec>
            {
                new LeafSpawnSpec(-263.1881f, 4.67327f, -375.881f, Serum4Tpl, "serum4", "实验室-4型血清", true)
            });
        }

        Location? streets = GetLeafLocationForSpawn("TarkovStreets", "TarkovStreets", "Streets");
        if (streets != null)
        {
            InjectLeafSpawnsInto(streets, "街区", new List<LeafSpawnSpec>
            {
                new LeafSpawnSpec(-174.0598f, 14.65443f, 405.0232f, VideoTapeTpl, "tape1", "街区-《利兹与青鸟》录像带", true),
                new LeafSpawnSpec(-162.3541f, 14.82782f, 400.1817f, VideoTape2Tpl, "tape2", "街区-《银翼杀手2049》录像带", true),
                new LeafSpawnSpec(-194.1374f, 10.54795f, 403.9707f, VideoTape3Tpl, "tape3", "街区-《机器人之梦》录像带", true)
            });
        }

        Location? lighthouse = GetLeafLocationForSpawn("lighthouse", "Lighthouse");
        if (lighthouse != null)
        {
            InjectLeafSpawnsInto(lighthouse, "灯塔", new List<LeafSpawnSpec>
            {
                new LeafSpawnSpec(-371.0803f, 27.54371f, -629.8162f, SafeCaseTpl, "safecase", "灯塔-湖中木屋安全箱", true),
                new LeafSpawnSpec(-371.4939f, 27.58651f, -629.5448f, LanternNote2Tpl, "lanternnote2", "灯塔-湖中木屋Lantern字条", true)
            });
        }

        Location? woods = GetLeafLocationForSpawn("woods", "Woods");
        if (woods != null)
        {
            InjectLeafSpawnsInto(woods, "森林", new List<LeafSpawnSpec>
            {
                new LeafSpawnSpec(-267.0814f, 7.586497f, -412.2513f, FuelCanTpl, "fuelcan", "森林-地堡特殊燃料桶", true)
            });
        }
    }

    // ==================== 任务物品 ====================

    private void CreateLeafItems1217()
    {
        // 4型血清：TG-Vi-24 原型疫苗基底；12.24 07:20 版要求可作为录像带播放（父类 Tapes + TapeID 为空）
        CloneQuestItem(Serum4Tpl, RelicBaseTpl, "4型血清", "一系列血清中的第四号，这一支或许可以让Leaf跑的飞快。",
            parentOverride: RelicParentId, tapeId: "");

        CloneQuestItem(VideoTapeTpl, VideoTapeBaseTpl, "《利兹与青鸟》录像带",
            "一盘录像带，里面刻录着动画影片《利兹与青鸟》，这部影片主要刻画了两个女孩子之间的青春思绪。");
        CloneQuestItem(VideoTape2Tpl, VideoTapeBaseTpl, "《银翼杀手2049》录像带",
            "一盘录像带，里面刻录着影片《银翼杀手2049》，这部影片主要探讨了仿生人的存在与真实。");
        CloneQuestItem(VideoTape3Tpl, VideoTapeBaseTpl, "《机器人之梦》录像带",
            "一盘录像带，里面刻录着动画影片《机器人之梦》，这部影片主要讲述了一只小狗和一个机器人从相逢到别离的故事。");
        CloneQuestItem(SafeCaseTpl, SafeCaseBaseTpl, "Linna留下的安全箱", "遗弃者们留下的安全箱。");
        CloneQuestItem(LanternNote2Tpl, NoteBaseTpl, "Lantern写下的字条", "一张字条，看起来有人刚刚离开并留下了这个。", LanternNote2Text);
        CloneQuestItem(FuelCanTpl, FuelCanBaseTpl, "特殊的燃料桶", "船只要用到的燃料桶。");
        CreateNoteItem(LeafUnknownNoteTpl, NoteBaseGuardNoteTpl, "不知谁写下的字条", "不知是谁写下的字条", Blank, evidence: true);
    }

    /// <summary>把原版物品克隆成不可出售、死亡不掉落的任务交付物（父类沿用原版）。
    /// 档位对齐 Aster 任务物品档与 Leaf 已验证的对讲机 f02f：QuestItem=true、Personal=false，
    /// 拾取自动进任务物品栏（原生路由，不进证据收集档路由兜底）；CanSell=false / Discard=-1 / 死亡保留。
    /// 字条基底额外写入正文 locale（AddNotePage）。</summary>
    private void CloneQuestItem(string tpl, string baseTpl, string name, string description, string noteText = "",
        string? parentOverride = null, string? tapeId = null)
    {
        if (!_templateTable.Items.TryGetValue(new MongoId(baseTpl), out TemplateItem? baseItem) || baseItem?.Parent == null)
        {
            _logger.Error("[Leaf] 任务物品基底不存在: " + baseTpl + " (" + name + ")");
            return;
        }
        bool isNote = baseTpl == NoteBaseTpl || baseTpl == NoteBaseGuardNoteTpl;
        var overrideProps = new TemplateItemProperties
        {
            CanSellOnRagfair = false,
            QuestItem = true,
            Personal = false,
            IsNotDeletableFromQuestStashAfterQuestComplete = true,
            QuestStashMaxCount = 1.0,
            DiscardLimit = -1.0,
            LootExperience = 100
        };
        if (tapeId != null)
        {
            overrideProps.TapeID = tapeId;
        }
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(baseTpl),
            NewId = new MongoId(tpl),
            // 字条基底强制挂 Notes 笔记父类（对齐旧 CreateNoteItem 与 Aster 可读故事物品）；显式指定优先，其余沿用基底父类
            ParentId = parentOverride != null ? new MongoId(parentOverride)
                : (isNote ? new MongoId(NotesParentId) : baseItem.Parent),
            NewItemName = "item_info_leaf_" + tpl,
            OverrideProperties = overrideProps,
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = LeafItemLocales(tpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = name, ShortName = name, Description = description }
            })
        }, null);
        if (!result.Success)
        {
            _logger.Error("[Leaf] 任务物品创建失败: " + name + " -> " + string.Join("; ", result.Errors));
            return;
        }
        // 克隆会丢尺寸/重量/堆叠，从基底还原；evidence=false = 活动任务物档（QI=true、Personal=false）。
        FixLeafClobberedProps(baseTpl, tpl);
        EnforceKeepProps(tpl, false);
        // 死亡保留登记（LeafQuestItemKeepPatch 强制不随死亡/撤离失败被清）。
        LeafQuestItemKeepPatch.QuestItemTpls.Add(new MongoId(tpl));
        // 字条基底：写入正文 locale，否则阅读界面回退显示模板 ID。
        if (isNote)
        {
            AddNotePage(tpl, noteText);
        }
        Detail("[Leaf] 任务物品已创建: " + name + " (" + tpl + ")");
    }

    private void CreateLeafQuests1217()
    {
        CreateLeafQuest2355();
        CreateLeafQuest236();
        CreateLeafQuest237();
        CreateLeafQuest238();
        CreateLeafQuest239();
        CreateLeafQuest240();
        CreateLeafQuest2401();
        CreateLeafQuest2402();
        CreateLeafQuest241();
        CreateLeafQuest242();
        CreateLeafQuest243();
        CreateLeafQuest2435();
        CreateLeafQuest244();
        CreateLeafQuest245();
        CreateLeafQuest246();
        CreateLeafQuest247();
        CreateLeafQuest248();
        CreateLeafQuest249();
        CreateLeafStage7();
        CreateLeafStage8();
        CreateLeafChapter2Stage5();
        CreateLeafChapter2Stage6();
        CreateLeafChapter2Stage7();
        CreateLeafQuest261Sea();
        CreateLeafQuest264();
        CreateLeafAchievementTriggerQuests();
    }

    // ==================== q235.5 食物 ====================
    private void CreateLeafQuest2355()
    {
        string q = Quest2355Id;
        var foodTpls = LeafFoodTplList();
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest235Id, QuestStatusEnum.Success),
                TraderLoyaltyCondition(LeafCondId(), 1, TraderId, 4)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                HandoverCondition(LeafCondId(), 0, foodTpls, 1.0, false)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.Completion;
        quest.InstantComplete = false; // 普通可见上交任务：靠 Handover AFF 驱动，不接取即自动提交
        quest.Rewards = LeafRewards1217(8000.0, 0.2);
        quest.Image = LeafQuestImage236;
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "上交一份食物"),
                StageTexts(q, "", Blank, Blank))
        });
        LogLeafQuestResult(result, "235.5 · 食物");
    }

    // ==================== q236 谎言（Lantern 对话）====================
    private void CreateLeafQuest236()
    {
        CreateLeafDialogQuest1217(Quest236Id, Quest236DoneVar, Quest235Id, "236 谎言", 0.0, 0.0, LanternTraderId, Dialog236Id);
    }

    // ==================== q237 豪宅 ====================
    private void CreateLeafQuest237()
    {
        string q = Quest237Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest236Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                CumulativeKillCondition(MapLighthouse, 5.0)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdLighthouse;
        quest.Type = QuestTypeEnum.Elimination;
        quest.InstantComplete = false; // 普通可见击杀任务：靠 Counter 击杀 AFF 驱动
        quest.Rewards = LeafRewards1217(80000.0, 0.2);
        quest.Image = LeafQuestImage236;
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest, GoalTexts(quest, "在灯塔清理出从海边小屋到豪宅的道路，击杀任意五个目标。"),
                StageTexts(q, "", Blank, Blank))
        });
        LogLeafQuestResult(result, "237 · 豪宅");
    }

    // ==================== q238 大冒险（Leaf 对话）====================
    private void CreateLeafQuest238()
    {
        CreateLeafDialogQuest1217(Quest238Id, Quest238DoneVar, Quest237Id, "238 大冒险", 0.0, 0.0, TraderId, Dialog238Id);
    }

    // ==================== q239 超级商场 ====================
    private void CreateLeafQuest239()
    {
        string q = Quest239Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest238Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                OneSessionKillCondition(MapLighthouse, 3.0),
                OneSessionKillCondition(MapReserve, 3.0),
                OneSessionKillCondition(MapCustoms, 3.0),
                OneSessionKillCondition(MapInterchange, 3.0),
                ExploreCondition(ZoneTrendShop, MapInterchange),
                ExploreCondition(ZoneDinoShop, MapInterchange),
                ExploreCondition(ZoneTopBrandShop, MapInterchange)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.Exploration;
        quest.InstantComplete = false; // 普通可见探索/击杀任务：靠 AFF 驱动
        quest.Rewards = LeafRewards1217(80000.0, 0.2);
        quest.Image = LeafQuestImage236;
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest,
                    "清理道路，在灯塔击杀任意三个目标（在同一场战局中完成）。",
                    "在储备站击杀任意三个目标（在同一场战局中完成）。",
                    "在海关击杀任意三个目标（在同一场战局中完成）。",
                    "在立交桥击杀任意三个目标（在同一场战局中完成）。",
                    "检查tRend商店。",
                    "检查DINO CLOTHES商店。",
                    "检查TOP BRAND商店。"),
                StageTexts(q, "", Blank, Blank))
        });
        LogLeafQuestResult(result, "239 · 超级商场");
    }

    // ==================== q240 新衣（Leaf 对话）====================
    private void CreateLeafQuest240()
    {
        CreateLeafDialogQuest1217(Quest240Id, Quest240DoneVar, Quest239Id, "240 新衣", 0.0, 0.0, TraderId, Dialog240Id);
    }

    // ==================== q240.1 喝大酒 ====================
    private void CreateLeafQuest2401()
    {
        string q = Quest2401Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest240Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                HandoverCondition(LeafCondId(), 0, new List<string> { VodkaTpl }, 1.0, false),
                HandoverCondition(LeafCondId(), 1, new List<string> { WhiskeyTpl }, 1.0, false),
                HandoverCondition(LeafCondId(), 2, new List<string> { MoonshineTpl }, 1.0, false),
                HandoverCondition(LeafCondId(), 3, new List<string> { BeerTpl }, 1.0, false)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.Completion;
        quest.InstantComplete = false; // 普通可见上交任务：靠 Handover AFF 驱动
        quest.Rewards = LeafRewards1217(80000.0, 0.2);
        quest.Image = LeafQuestImage236;
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest, "上交Tarkovskaya瓶装伏特加。", "上交Dan Jackiel瓶装威士忌。", "上交“凶狠跑刀崽”私酒。", "上交瓶装Pevko淡啤酒。"),
                StageTexts(q, "", Blank, Blank))
        });
        LogLeafQuestResult(result, "240.1 · 喝大酒");
    }

    // ==================== q240.2 喝饮料 ====================
    private void CreateLeafQuest2402()
    {
        string q = Quest2402Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest2401Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                HandoverCondition(LeafCondId(), 0, new List<string> { VitaJuiceTpl }, 1.0, false),
                HandoverCondition(LeafCondId(), 1, new List<string> { AppleJuiceTpl }, 1.0, false),
                HandoverCondition(LeafCondId(), 2, new List<string> { GrapefruitJuiceTpl }, 1.0, false),
                HandoverCondition(LeafCondId(), 3, new List<string> { VodkaTpl }, 1.0, false)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.Completion;
        quest.InstantComplete = false; // 普通可见上交任务：靠 Handover AFF 驱动
        quest.Rewards = LeafRewards1217(80000.0, 0.2);
        quest.Image = LeafQuestImage236;
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest, "上交Vita果汁。", "上交苹果汁。", "上交西柚汁。", "上交一瓶Tarkovskaya瓶装伏特加。"),
                StageTexts(q, "", Blank, Blank))
        });
        LogLeafQuestResult(result, "240.2 · 喝饮料");
    }

    // ==================== q241 真相（Lantern 对话）====================
    private void CreateLeafQuest241()
    {
        CreateLeafDialogQuest1217(Quest241Id, Quest241DoneVar, Quest2402Id, "241 真相", 0.0, 0.0, LanternTraderId, Dialog241Id);
    }

    // ==================== q242 电影院 ====================
    private void CreateLeafQuest242()
    {
        string q = Quest242Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest241Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                OneSessionKillCondition(MapLighthouse, 3.0),
                OneSessionKillCondition(MapWoods, 3.0),
                OneSessionKillCondition(MapFactoryDay, 3.0),
                OneSessionKillCondition(MapLaboratory, 3.0),
                OneSessionKillCondition(MapStreets, 3.0),
                FindItemCondition(LeafCondId(), 10, new List<string> { VideoTapeTpl, VideoTape2Tpl, VideoTape3Tpl }, 3.0),
                HandoverCondition(LeafCondId(), 11, LeafFoodTplList(), 5.0, false)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.Exploration;
        quest.InstantComplete = false; // 普通可见探索/击杀/上交任务：靠 AFF 驱动
        quest.Rewards = LeafRewards1217(80000.0, 0.5);
        quest.Image = LeafQuestImage236;
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest,
                    "清理道路，在灯塔击杀任意三个目标（在同一场战局中完成）。",
                    "在森林击杀任意三个目标（在同一场战局中完成）。",
                    "在工厂击杀任意三个目标（在同一场战局中完成）。",
                    "在实验室击杀任意三个目标（在同一场战局中完成）。",
                    "在街区击杀任意三个目标（在同一场战局中完成）。",
                    "在街区的电影院内找到三盘电影录像带。",
                    "准备五份适合看电影吃的零食。"),
                StageTexts(q, "", Blank, Blank))
        });
        LogLeafQuestResult(result, "242 · 电影院");
    }

    // ==================== q243 死者（Leaf 对话）====================
    private void CreateLeafQuest243()
    {
        CreateLeafDialogQuest1217(Quest243Id, Quest243DoneVar, Quest242Id, "243 死者", 0.0, 0.0, TraderId, Dialog243Id);
    }

    // ==================== q243.5 火车（普通撤离任务：灯塔装甲列车）====================
    private void CreateLeafQuest2435()
    {
        string q = Quest2435Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest243Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                CounterCondition(LeafCondId(), 0, LeafCondId(), new List<QuestConditionCounterCondition>
                {
                    ExitNameSub(LeafCondId(), LighthouseTrainExit),
                    LocationSub(LeafCondId(), MapLighthouse)
                }, 1.0)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdLighthouse;
        quest.Type = QuestTypeEnum.Completion;
        quest.InstantComplete = false; // 普通可见撤离任务：靠撤离 Counter AFF 驱动
        quest.Rewards = LeafRewards1217(80000.0, 0.5);
        quest.Image = LeafQuestImage236;
        CreateQuestResult result = CreateLeafDialogueQuestTexts(quest, "243.5 火车");
        LogLeafQuestResult(result, "243.5 · 火车");
    }

    // ==================== q244 抉择（Lantern 对话）====================
    private void CreateLeafQuest244()
    {
        string q = Quest244Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest2435Id, QuestStatusEnum.Success),
                // 前置：迷宫里的实验员笔记（物品，不是 Aster 的任务）
                FindItemCondition(LeafCondId(), 1, AsterExperimenterNoteTpl)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                GlobalVariableCondition(LeafCondId(), 0, Quest244DoneVar, 1.0, "==")
            },
            Fail = new List<QuestCondition>()
        });
        quest.TraderId = new MongoId(LanternTraderId);
        quest.Location = "any";
        quest.IsStoryQuest = false;
        quest.NotDisplayedQuest = true;
        quest.DialogueId = new MongoId(Dialog244Id);
        quest.MailSettings = new QuestMailSettings
        {
            IsEnabled = true,
            FromTraderId = new MongoId(LanternTraderId),
            EntryPoint = "InLobby",
            DialogueId = new MongoId(Dialog244Id),
            DialogueTraderId = new MongoId(LanternTraderId),
            WhileAvailableMessageText = Blank
        };
        quest.Type = QuestTypeEnum.Completion;
        quest.Rewards = LeafRewards1217(0.0, 0.0);
        CreateQuestResult result = CreateLeafDialogueQuestTexts(quest, "244 抉择");
        LogLeafQuestResult(result, "244 · 抉择");
    }

    // ==================== q245 灯火 ====================
    private void CreateLeafQuest245()
    {
        string q = Quest245Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest244Id, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                FindItemCondition(LeafCondId(), 0, SafeCaseTpl),
                FindItemCondition(LeafCondId(), 1, LanternNote2Tpl)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdLighthouse;
        quest.Type = QuestTypeEnum.PickUp;
        quest.InstantComplete = false; // 普通可见拾取任务：靠 FindItem AFF 驱动
        quest.Rewards = LeafRewards1217(80000.0, 0.5);
        quest.Image = LeafQuestImage245;
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest, "在灯塔湖中的木屋里找到Linna的安全箱。", "在灯塔湖中的木屋里找到Lantern写下的字条。"),
                StageTexts(q, "", Blank, Blank))
        });
        LogLeafQuestResult(result, "245 · 灯火");
    }

    // ==================== q246 抉择（Leaf 对话）====================
    private void CreateLeafQuest246()
    {
        CreateLeafDialogQuest1217(Quest246Id, Quest246DoneVar, Quest245Id, "246 抉择", 0.0, 0.0, TraderId, Dialog246Id);
    }

    // ==================== q247 燃料 ====================
    private void CreateLeafQuest247()
    {
        string q = Quest247Id;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest246Id, QuestStatusEnum.Success),
                // 只在 q246 选了「转身离开」后才出现
                GlobalVariableCondition(LeafCondId(), 1, FlagTurnVar, 1.0, "==")
            },
            AvailableForFinish = new List<QuestCondition>
            {
                FindItemCondition(LeafCondId(), 0, FuelCanTpl)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdWoods;
        quest.Type = QuestTypeEnum.PickUp;
        quest.InstantComplete = false; // 普通可见拾取任务：靠 FindItem AFF 驱动
        quest.Rewards = LeafRewards1217(80000.0, 4.0);
        quest.Image = LeafQuestImage247;
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest, "在森林的地堡里找到特殊燃料桶。"),
                StageTexts(q, "", Blank, Blank))
        });
        LogLeafQuestResult(result, "247 · 燃料");
    }

    // ==================== q248 彼岸（Leaf 对话）====================
    private void CreateLeafQuest248()
    {
        CreateLeafDialogQuest1217(Quest248Id, Quest248DoneVar, Quest247Id, "248 彼岸", 0.0, 0.0, TraderId, Dialog248Id);
    }

    // ==================== q249 暮生羽蝶，破碎流火 ====================
    private void CreateLeafQuest249()
    {
        string q = Quest249Id;
        var conds = new List<QuestCondition>
        {
            // 灯塔 12（同场）
            OneSessionKillCondition(MapLighthouse, 12.0),
            // 其余 9 张图各 7（同场）：海岸线 / 森林 / 工厂 / 实验室 / 街区 / 中心区 / 立交桥 / 海关 / 储备站
            // 实验室/中心区有多个同名版本地图，逗号分隔写入同一 Location 子条件（OR）
            OneSessionKillCondition(MapShoreline, 7.0),
            OneSessionKillCondition(MapWoods, 7.0),
            OneSessionKillCondition(MapFactoryDay, 7.0),
            OneSessionKillCondition("laboratory,laboratory_dark,laboratory_event", 7.0),
            OneSessionKillCondition(MapStreets, 7.0),
            OneSessionKillCondition("Sandbox,Sandbox_high,Sandbox_start", 7.0),
            OneSessionKillCondition(MapInterchange, 7.0),
            OneSessionKillCondition(MapCustoms, 7.0),
            OneSessionKillCondition(MapReserve, 7.0)
        };
        conds.Add(CounterCondition(LeafCondId(), 20, LeafCondId(), new List<QuestConditionCounterCondition>
        {
            KillsSub(LeafCondId(), "Savage", null, 0.0, LeafBossRoles())
        }, 7.0, "Elimination"));

        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Quest246Id, QuestStatusEnum.Success),
                // 12.24 版：仅 q248「下船」分支（f093 == 2）才解锁 q249；原地(1)走 Aster q253，留船不置位
                GlobalVariableCondition(LeafCondId(), 1, FlagFinalPathVar, 2.0, "==")
            },
            AvailableForFinish = conds,
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.Exploration;
        quest.InstantComplete = false; // 普通可见击杀/Boss 任务：靠 Counter AFF 驱动
        quest.Rewards = LeafRewards1217(200000.0, 0.0);
        quest.Image = LeafQuestImage249;
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest,
                    "在灯塔击杀 12 名目标（在同一战局中完成）。",
                    "在海岸线击杀 7 名目标（在同一战局中完成）。",
                    "在森林击杀 7 名目标（在同一战局中完成）。",
                    "在工厂击杀 7 名目标（在同一战局中完成）。",
                    "在实验室击杀 7 名目标（在同一战局中完成）。",
                    "在塔科夫街区击杀 7 名目标（在同一战局中完成）。",
                    "在中心区击杀 7 名目标（在同一战局中完成）。",
                    "在立交桥击杀 7 名目标（在同一战局中完成）。",
                    "在海关击杀 7 名目标（在同一战局中完成）。",
                    "在储备站击杀 7 名目标（在同一战局中完成）。",
                    "击杀七名 Boss 单位（击杀任意七名 Boss 完成）。"),
                StageTexts(q, "", Blank, Blank))
        });
        LogLeafQuestResult(result, "249 · 暮生羽蝶，破碎流火");
    }

    // ==================== 章节一 阶段7（12.24：4型血清 + Lantern字条，去掉老2型）====================
    private void CreateLeafStage7()
    {
        string q = Stage7QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Stage6QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                FindItemCondition(LeafCondId(), 0, Serum4Tpl),
                // 不能直接引用 LanternNote2Tpl 的 FindItem：客户端只要活动任务（本阶段）要求该 QuestItem 就会提前显示刷点，
                // 导致 q245 尚未开启时湖中木屋的字条已可拾取。改为等待 q245 完成，字条只由 q245 的拾取目标放行。
                QuestStatusCondition(LeafCondId(), 1, Quest245Id, QuestStatusEnum.Success)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdLaboratory;
        quest.Type = QuestTypeEnum.PickUp;
        quest.IsStoryQuest = true;
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = ChapterNote7Id,
            ["Success"] = null,
            ["Fail"] = null
        };
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest,
                    "为了未来可能发生的事情做好准备，在实验室里帮助Leaf找到更多的血清。",
                    "等待Lantern的消息。"),
                StageTexts(q, ChapterNote7Id,
                    "你向Leaf坦诚了一切，现在，无论未来是什么样的，她都会和你一起面对。",
                    Blank))
        });
        LogLeafQuestResult(result, "阶段7 · 找到4型血清与Lantern的字条");
    }

    // ==================== 章节一 阶段8（12.24：完成 q248 即完成，章节收尾）====================
    private void CreateLeafStage8()
    {
        string q = Stage8QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Stage7QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                // 12.24 版：取回燃油、送 Leaf 离开塔科夫（完成 q248 彼岸即章节完成）
                QuestStatusCondition(LeafCondId(), 0, Quest248Id, QuestStatusEnum.Success)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.Completion;
        quest.IsStoryQuest = true;
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = ChapterNote8Id,
            ["Success"] = ChapterEndNote1Id,
            ["Fail"] = null
        };
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest, "取回船只需要的燃油，送Leaf离开塔科夫。"),
                StageTexts(q, ChapterNote8Id,
                    "正常通过安检离开这里已无法奢望，但Lantern为你指出了另一条道路。\n那份能够让她帮助遗弃者们的血清毫无疑问会杀死她。为了一个不确定的希望去让一个人走向几乎注定的死亡，这真的是你想要的吗？",
                    Blank,
                    ChapterEndNote1Id,
                    "你迈向了一切的终点——又或者是一个崭新的未来。\n回头看吧，在无数由牺牲谱写的篇章里，只有你能找到一切的答案。"))
        });
        LogLeafQuestResult(result, "阶段8 · 送Leaf离开塔科夫（章节一收尾）");
    }

    // ==================== 章节二 阶段5 ====================
    private void CreateLeafChapter2Stage5()
    {
        string q = Chapter2Stage5QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Chapter2Stage4QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                // 找到迷宫里的实验员笔记（物品前置）
                FindItemCondition(LeafCondId(), 0, AsterExperimenterNoteTpl),
                QuestStatusCondition(LeafCondId(), 1, Quest244Id, QuestStatusEnum.Success)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.Completion;
        quest.IsStoryQuest = true;
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = Chapter2Note5Id,
            ["Success"] = null,
            ["Fail"] = null
        };
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest, "找到迷宫里的实验员笔记。", "完成Lantern的抉择。"),
                StageTexts(q, Chapter2Note5Id,
                    "遗弃者们留下的痕迹散落在迷宫的每一个角落，你得先找到那位实验员写下的东西，才有资格和Lantern谈条件。",
                    Blank))
        });
        LogLeafQuestResult(result, "章节二阶段5 · 实验员笔记与抉择");
    }

    // ==================== 章节二 阶段6 ====================
    private void CreateLeafChapter2Stage6()
    {
        string q = Chapter2Stage6QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Chapter2Stage5QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                // 阅读 Lantern 写下的字条后完成
                CompletableItemCondition(LeafCondId(), 0, LanternNote2Tpl)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = LocIdLighthouse;
        quest.Type = QuestTypeEnum.PickUp;
        quest.IsStoryQuest = true;
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = Chapter2Note6Id,
            ["Success"] = null,
            ["Fail"] = null
        };
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest, "阅读Lantern写下的字条。"),
                StageTexts(q, Chapter2Note6Id,
                    "字条上的字迹很急，写它的人显然没有打算等谁回来。",
                    Blank))
        });
        LogLeafQuestResult(result, "章节二阶段6 · 阅读Lantern的字条");
    }

    // ==================== 章节二 阶段7（12.24 新增：帮助遗弃者们救出骑士 = 完成 Aster q37 黑色军团）====================
    private const string AsterQuest37Id = "65a000000000000000000414";
    private const string AsterQuest260Id = "65a00000000000000000043f";
    private const string Quest261SeaDoneVar = LeafIdPrefix + "089";

    private void CreateLeafChapter2Stage7()
    {
        string q = Chapter2Stage7QuestId;
        Quest quest = NewLeafQuest(q, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>
            {
                QuestStatusCondition(LeafCondId(), 0, Chapter2Stage6QuestId, QuestStatusEnum.Success)
            },
            AvailableForFinish = new List<QuestCondition>
            {
                // 跨 mod 引用：Aster 的 37.黑色军团 完成即完成
                QuestStatusCondition(LeafCondId(), 0, AsterQuest37Id, QuestStatusEnum.Success)
            },
            Fail = new List<QuestCondition>()
        });
        quest.Location = "any";
        quest.Type = QuestTypeEnum.Completion;
        quest.IsStoryQuest = true;
        quest.Notes = new Dictionary<string, object?>
        {
            ["Started"] = Chapter2Note7Id,
            ["Success"] = ChapterEndNote2Id,
            ["Fail"] = null
        };
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = LeafQuestLocales(quest,
                GoalTexts(quest, "帮助遗弃者们救出骑士。"),
                StageTexts(q, Chapter2Note7Id,
                    "平民、士兵、实验体、复仇者，没有哪一个词语能够准确的描述这群人。遗弃者们诞生于一场彻头彻尾的人造悲剧，但即使如此，她们却仍然点燃了自己破碎的躯壳，试图去烧尽那些埋藏于整个世界之下的阴霾。\n无人会为她们加冕，也无人会为她们喝彩，甚至若不是你亲眼见证，她们的故事或许会就这样无声地消逝在塔科夫里。\nLantern希望你可以带着Leaf一起离开塔科夫。然而，如果就此离开，在此后的人生里，你真的还能够宁静的回顾这一段过去吗？",
                    Blank,
                    ChapterEndNote2Id,
                    "即使整个世界已经堕落到了它癫狂的尽头，也依然会有人愿意为了矫正它而燃烧一切。"))
        });
        LogLeafQuestResult(result, "章节二阶段7 · 帮助遗弃者们救出骑士");
    }

    // ==================== q261 渊海歌（Leaf 对话任务，完美结局后日谈；12.24 新增）====================
    private void CreateLeafQuest261Sea()
    {
        CreateLeafDialogQuest1217(Quest261SeaId, Quest261SeaDoneVar, AsterQuest260Id, "261 渊海歌",
            0.0, 0.0, TraderId, Dialog261SeaId, null, "any", AchSeaSongId);
    }

    // ==================== q264 般若（Leaf 对话任务；q248 留在船上 + Aster q40 春日后开启）====================
    private void CreateLeafQuest264()
    {
        CreateLeafDialogQuest1217(Quest264Id, Quest264DoneVar, AsterQuest40Id, "264 般若",
            0.0, 0.0, TraderId, Dialog264Id,
            new List<QuestCondition>
            {
                GlobalVariableCondition(LeafCondId(), 0, FlagChapter1EndVar, 1.0, "=="),
                // 排除 q248「下船」分支（f093==2，之后完成 q249 也会置 f099=1）；q264 只属于留在船上分支
                GlobalVariableCondition(LeafCondId(), 1, FlagFinalPathVar, 2.0, "!=")
            }, "any", AchFireId);
    }

    // ==================== 通用构造小工具 ====================

    /// <summary>普通对话任务：AFS=前一任务完成，AFF=对话完成 flag（及可选附加条件）</summary>
    private void CreateLeafDialogQuest1217(string questId, string doneVar, string prevQuestId, string label,
        double exp, double standing, string hostTraderId, string dialogueId,
        List<QuestCondition>? extraAfs = null, string location = "any", string? achievementId = null)
    {
        var afs = new List<QuestCondition>
        {
            QuestStatusCondition(LeafCondId(), 0, prevQuestId, QuestStatusEnum.Success)
        };
        if (extraAfs != null && extraAfs.Count > 0)
        {
            afs.AddRange(extraAfs);
        }
        Quest quest = NewLeafQuest(questId, new QuestConditionTypes
        {
            AvailableForStart = afs,
            AvailableForFinish = new List<QuestCondition>
            {
                GlobalVariableCondition(LeafCondId(), 0, doneVar, 1.0, "==")
            },
            Fail = new List<QuestCondition>()
        });
        // 对话任务骨架（与 NewDialogueQuest / Aster 对话任务同口径）：
        // 隐身不进任务列表、绑定对话元素、消息中心邀请按宿主商人（Leaf / Lantern）发出。
        quest.TraderId = new MongoId(hostTraderId);
        quest.Location = "any";
        quest.IsStoryQuest = false;
        quest.NotDisplayedQuest = true;
        quest.DialogueId = new MongoId(dialogueId);
        quest.MailSettings = new QuestMailSettings
        {
            IsEnabled = true,
            FromTraderId = new MongoId(hostTraderId),
            EntryPoint = "InLobby",
            DialogueId = new MongoId(dialogueId),
            DialogueTraderId = new MongoId(hostTraderId),
            WhileAvailableMessageText = Blank
        };
        quest.Type = QuestTypeEnum.Completion;
        quest.Rewards = LeafRewards1217(exp, standing);
        if (!string.IsNullOrEmpty(achievementId))
        {
            quest.Rewards["Success"].Add(AchievementReward(LeafRewardId(), achievementId));
        }
        CreateQuestResult result = CreateLeafDialogueQuestTexts(quest, label);
        LogLeafQuestResult(result, label);
    }

    private Dictionary<string, List<Reward>> LeafRewards1217(double exp, double standing)
    {
        var success = new List<Reward>();
        if (exp > 0)
        {
            success.Add(ExpReward(LeafRewardId(), exp));
        }
        if (standing > 0)
        {
            success.Add(StandingReward(LeafRewardId(), TraderId, standing));
        }
        return new Dictionary<string, List<Reward>>
        {
            ["Started"] = new List<Reward>(),
            ["Success"] = success,
            ["Fail"] = new List<Reward>()
        };
    }

    /// <summary>同一场战局内击杀 N 名敌人（可带地图限定；多个地图用逗号分隔 = 任一地图命中；目标为任意敌人）</summary>
    private QuestCondition OneSessionKillCondition(string locationIds, double count)
    {
        List<QuestConditionCounterCondition> subs = new List<QuestConditionCounterCondition>
        {
            // 必须是 Any（原版击杀任意敌人用 Any；Savage 只算 Scav 阵营，PMC/Boss/邪教徒不计数）
            KillsSub(LeafCondId(), "Any", null, 0.0)
        };
        // 多地图必须放进同一个 Location 子条件的数组里（数组内 OR）；逐个 Add 会变成同时满足多张图（AND），永远不可能达成
        string[] locs = locationIds.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        if (locs.Length > 0)
        {
            subs.Add(LocationSub(LeafCondId(), locs));
        }
        QuestCondition cond = CounterCondition(LeafCondId(), 0, LeafCondId(), subs, count, "Elimination");
        cond.OneSessionOnly = true;
        return cond;
    }

    /// <summary>跨战局累计击杀 N 名任意敌人（可限定地图；不要求同一场战局）</summary>
    private QuestCondition CumulativeKillCondition(string locationIds, double count)
    {
        List<QuestConditionCounterCondition> subs = new List<QuestConditionCounterCondition>
        {
            KillsSub(LeafCondId(), "Any", null, 0.0)
        };
        string[] locs = locationIds.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        if (locs.Length > 0)
        {
            subs.Add(LocationSub(LeafCondId(), locs));
        }
        QuestCondition cond = CounterCondition(LeafCondId(), 0, LeafCondId(), subs, count, "Elimination");
        cond.OneSessionOnly = false;
        return cond;
    }

    /// <summary>到访某地图某区域（原版 Exploration/VisitPlace 同款）</summary>
    private QuestCondition ExploreCondition(string zoneId, string locationId)
    {
        int index = 0;
        QuestCondition cond = new QuestCondition
        {
            Id = new MongoId(LeafCondId()),
            Index = index,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            Value = 1.0,
            Type = "Exploration",
            Counter = new QuestConditionCounter
            {
                Id = LeafCondId(),
                Conditions = new List<QuestConditionCounterCondition>
                {
                    new QuestConditionCounterCondition
                    {
                        Id = new MongoId(LeafCondId()),
                        DynamicLocale = false,
                        Target = new ListOrT<string>(null, zoneId),
                        Value = 1.0,
                        ConditionType = "VisitPlace"
                    },
                    LocationSub(LeafCondId(), locationId)
                }
            },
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
        return cond;
    }

    /// <summary>指定撤离点撤离（原版 ExitName 同款）</summary>
    private static QuestConditionCounterCondition ExitNameSub(string id, string exitName)
    {
        return new QuestConditionCounterCondition
        {
            Id = new MongoId(id),
            DynamicLocale = false,
            ExitName = exitName,
            ConditionType = "ExitName"
        };
    }

    /// <summary>食物列表：直接子类为「食物」分类的物品（运行时从 items 表取，避免手抄漏项）</summary>
    private List<string> LeafFoodTplList()
    {
        MongoId foodId = new MongoId(FoodCategoryId);
        return _templateTable.Items
            .Where(kv => kv.Value?.Parent != null && (string)kv.Value.Parent == (string)foodId)
            .Select(kv => (string)kv.Key)
            .Where(tpl => tpl != VideoTapeTpl && tpl != Serum4Tpl)
            .Distinct()
            .ToList();
    }

    /// <summary>Boss 角色名（用于 q249「任意 7 名 Boss」；仅保留 SPT 13.5 bots\types 中真实存在的 boss 角色）</summary>
    private static List<string> LeafBossRoles()
    {
        return new List<string>
        {
            "bossBully", "bossGluhar", "bossKilla", "bossSanitar", "bossTagilla",
            "bossKojaniy", "bossKolontay", "bossKnight", "bossZryachiy",
            "bossBoar", "bossPartisan"
        };
    }
}

