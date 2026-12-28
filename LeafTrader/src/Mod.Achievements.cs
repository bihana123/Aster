using System;
using System.Collections.Generic;
using System.Linq;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Utils.Json;

namespace LeafTrader;

public partial class LeafTraderLoad
{
    // 12.24 成就：全部使用原版客户端成就条件（Quest 条件），由客户端监听任务状态后解锁。
    internal const string AchInheritorId = "65a0000000000000000004a0"; // 继承者（Aster 注册）
    internal const string AchFireId = "65a0000000000000000004a1";       // 火种
    internal const string AchSeductiveId = "65a0000000000000000004a2";  // 靡靡之音
    internal const string AchFlowerRainId = "65a0000000000000000004a3"; // 繁花雨
    internal const string AchSeaSongId = "65a0000000000000000004a4";    // 沫染尘
    internal const string AchDeepSeaId = "65a0000000000000000004a5";    // 渊海歌（12.26）

    // 12.27：全部成就改用原生 RewardType.Achievement 奖励，在对应任务 Success 奖励中直接发放。
    // 成就模板条件使用 Block（不参与条件评估），与原生结局成就「救星」同一机制。
    // 以下 f0c0/f0c1 任务仅为兼容旧存档保留的内部桥接任务，不再参与成就判定。
    private const string AchFireTriggerQuestId = LeafIdPrefix + "0c0";
    private const string AchFlowerRainTriggerQuestId = LeafIdPrefix + "0c1";
    private const string AchFireHoldVar = LeafIdPrefix + "1f0";
    private const string AchFlowerRainHoldVar = LeafIdPrefix + "1f1";

    // 12.26：普通任务条件不能接 AchievementUnlocked——客户端在战局初始化任务条件时
    // ConditionsConnectorsManagerQuestClientBackend.ConnectConditionAchievement 会 NRE。
    // 因此桥接任务只放一个永不满意的 GlobalVariableValue 占位条件（同火种/繁花雨触发任务），
    // 禁用 InstantComplete；由服务端在 pmc.Achievements 收齐五个成就后直接置桥接任务 Success。
    internal const string AchDeepSeaBridgeQuestId = LeafIdPrefix + "0c2";
    private const string AchDeepSeaBridgeHoldVar = LeafIdPrefix + "1e6";
    internal static readonly string[] DeepSeaRequiredAchievementIds =
    {
        AchInheritorId, AchFireId, AchSeductiveId, AchFlowerRainId, AchSeaSongId
    };

    private const string AsterQuest262Id = "65a00000000000000000043e"; // 繁花雨
    private const string AsterQuest263Id = "65a00000000000000000043d"; // 靡靡之音

    private void CreateLeafAchievementTriggerQuests()
    {
        CreateLeafAchievementTriggerQuest(AchFireTriggerQuestId, AchFireHoldVar, "成就触发·火种");
        CreateLeafAchievementTriggerQuest(AchFlowerRainTriggerQuestId, AchFlowerRainHoldVar, "成就触发·繁花雨");
        CreateLeafAchievementBridgeQuest();
    }

    /// <summary>
    /// 成就「渊海歌」的隐藏桥接任务：永不满意的全局变量占位条件，防止客户端自动完成；
    /// 仅在服务端确认五个成就已写入 pmc.Achievements 后由收敛层直接置 Success。
    /// </summary>
    private void CreateLeafAchievementBridgeQuest()
    {
        var finishConditions = new List<QuestCondition>
        {
            GlobalVariableCondition(LeafCondId(), 0, AchDeepSeaBridgeHoldVar, 1.0, "==")
        };

        Quest quest = NewLeafQuest(AchDeepSeaBridgeQuestId, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>(),
            AvailableForFinish = finishConditions,
            Fail = new List<QuestCondition>()
        });
        quest.Type = QuestTypeEnum.Completion;
        quest.Location = "";
        quest.IsStoryQuest = false;
        quest.InstantComplete = false;
        quest.NotDisplayedQuest = true;
        quest.Notes = null;
        LogLeafQuestResult(CreateLeafDialogueQuestTexts(quest, "成就桥接·渊海歌"), "成就桥接·渊海歌");
    }

    private void CreateLeafAchievementTriggerQuest(string questId, string varId, string label)
    {
        Quest quest = NewLeafQuest(questId, new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition>(),
            AvailableForFinish = new List<QuestCondition>
            {
                GlobalVariableCondition(LeafCondId(), 0, varId, 1.0, "==")
            },
            Fail = new List<QuestCondition>()
        });
        quest.Type = QuestTypeEnum.Completion;
        quest.Location = "";
        quest.IsStoryQuest = false;
        quest.InstantComplete = false;
        quest.NotDisplayedQuest = true;
        quest.Notes = null;
        LogLeafQuestResult(CreateLeafDialogueQuestTexts(quest, label), label + "（成就触发）");
    }

    private void RegisterLeafAchievements()
    {
        try
        {
            RegisterLeafAchievement(AchFireId, 901, "火种",
                "和Leaf一起逃离塔科夫。");
            RegisterLeafAchievement(AchSeductiveId, 902, "靡靡之音",
                "你逃离了塔科夫······但代价是什么？");
            RegisterLeafAchievement(AchFlowerRainId, 903, "繁花雨",
                "与Aster建立更加紧密的联结······？");
            RegisterLeafAchievement(AchSeaSongId, 904, "沫染尘",
                "与Leaf建立更加紧密的联结。");
            RegisterLeafAchievement(AchDeepSeaId, 905, "渊海歌",
                "踏遍每一个结局。");
            Detail("[Leaf] 成就已注册: 火种/靡靡之音/繁花雨/沫染尘/渊海歌");
        }
        catch (Exception ex)
        {
            _logger.Warning("[Leaf] RegisterLeafAchievements 异常: " + ex.GetBaseException().Message);
        }
    }

    private void RegisterLeafAchievement(string achId, int index, string name, string description)
    {
        bool exists = _templateTable.Achievements != null
            && _templateTable.Achievements.Any(a => a != null && (string)a.Id == achId);
        if (exists)
        {
            return;
        }

        var finishConditions = new List<QuestCondition> { BlockCondition(LeafCondId()) };

        Achievement ach = new Achievement
        {
            Index = index,
            Id = new MongoId(achId),
            ImageUrl = "/files/achievement/6a59f494033e98046303c376.png",
            AssetPath = "",
            Rewards = new List<Reward>(),
            Conditions = new AchievementQuestConditionTypes
            {
                AvailableForFinish = finishConditions,
                Fail = new List<QuestCondition>()
            },
            InstantComplete = false,
            ShowNotificationsInGame = true,
            ShowProgress = false,
            prefab = "",
            Rarity = "Seasonal",
            Hidden = false,
            ShowConditions = false,
            ProgressBarEnabled = false,
            Side = "Pmc"
        };
        _templateTable.Achievements.Add(ach);
        if (!_templateTable.CustomAchievements.Any(a => a != null && (string)a.Id == achId))
        {
            _templateTable.CustomAchievements.Add(ach);
        }

        foreach (string lang in DialogueLangs)
        {
            string langCapture = lang;
            if (_localeTable.Global.TryGetValue(lang, out var lazy) && lazy != null)
            {
                lazy.AddTransformer(dict =>
                {
                    if (dict != null)
                    {
                        LeafAchievementLocale? loc = null;
                        if (_localeFiles.TryGetValue(langCapture, out LeafLocaleFile? lf) && lf.Achievements != null)
                        {
                            lf.Achievements.TryGetValue(achId, out loc);
                        }
                        dict[achId + " name"] = string.IsNullOrWhiteSpace(loc?.Name) ? name : loc!.Name!;
                        dict[achId + " description"] = string.IsNullOrWhiteSpace(loc?.Description) ? description : loc!.Description!;
                    }
                    return dict;
                });
            }
        }
        _logger.Info("[Leaf] 成就已注册: " + achId + " " + name);
    }

    private static QuestCondition BlockCondition(string id)
    {
        return new QuestCondition
        {
            Id = new MongoId(id),
            Index = 0,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            ConditionType = "Block",
            Properties = new QuestConditionProperties
            {
                Index = 0,
                DynamicLocale = false,
                VisibilityConditions = new List<object>(),
                GlobalQuestCounterId = "",
                ParentId = ""
            }
        };
    }

    private static Reward AchievementReward(string id, string achievementId)
    {
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.Achievement,
            Target = achievementId,
            Unknown = true,
            GameMode = new List<string>(),
            AvailableInGameEditions = new HashSet<string>(),
            IllustrationConfig = new IllustrationConfig
            {
                Image = "",
                BigImage = "",
                IsBigImage = false
            },
            IsHidden = false,
            IsImportant = false
        };
    }

    /// <summary>
    /// 12.27：服务端在条件达成时主动写 pmc.Achievements。
    /// 原版只有在战局结束上报客户端成就字典时才写回服务端；藏身处解锁后未结束战局就转生/重启会丢失。
    /// </summary>
    internal static void WriteAchievementToProfile(PmcData? pmc, string achId, string name)
    {
        if (pmc == null)
        {
            return;
        }
        try
        {
            pmc.Achievements ??= new Dictionary<MongoId, long>();
            MongoId id = new MongoId(achId);
            if (pmc.Achievements.ContainsKey(id))
            {
                return;
            }
            pmc.Achievements[id] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            LeafTraderLoad.Logger?.Info("[Leaf] 成就已写入服务端档案: " + achId + " " + name);
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] 写入成就异常: " + ex.GetBaseException().Message);
        }
    }
}