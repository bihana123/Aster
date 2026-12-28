using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Services.InRaid;
using IoPath = System.IO.Path;

namespace LeafTrader;

/// <summary>
/// 成就 → 供货注入：已实装的成就奖励子弹绑定到对应成就，成就达成后把子弹写入该档案的供货单
/// （supply_data/&lt;sessionId&gt;.json），下次打开 Leaf 货架自动上架；每个档案每个成就只发一次。
///
/// 触达点（三处互补，统一走 Reconcile + 发放记录去重）：
///   1) LeafQuestSync.Converge 末尾（quest/list 前缀、QuestHelper.UpdateQuestState 后缀都会调用）——
///      任务一进 Success 立即发放，不依赖战后成就上报（q40/q263/火种触发任务都覆盖）；
///   2) LocationLifecycleService.ProcessAchievementRewards 后缀——战后成就同步时按成就 id 兜底补发；
///   3) LeafSupplyAccess.SyncSupplyAssort 开头——打开 Leaf 货架前再核对一次，同时让刚发的货立刻上架。
///
/// 绑定表：
///   骑士 f0a9 ← 成就「继承者」65a0000000000000000004a0 ← Aster q40 春日 65a000000000000000000434 Success，120 发
///   烈阳 f0aa ← 成就「火种」  65a0000000000000000004a1 ← Leaf q264 般若 65a00000000000000000f07d Success，180 发
///   零号 f0ab ← 成就「靡靡之音」65a0000000000000000004a2 ← Aster q263 65a00000000000000000043d Success，40 发
///   繁花雨 f0ac ← 成就「繁花雨」65a0000000000000000004a3 ← Aster q262 繁花雨 65a00000000000000000043e 或 q260 沫染尘 65a00000000000000000043f Success，180 发
///   沫染尘 f0ad ← 成就「沫染尘」65a0000000000000000004a4 ← 渊海歌 65a00000000000000000f07c Success，180 发
///   景原   f0ae ← 成就「渊海歌」65a0000000000000000004a5 ← 直接绑定成就入档（不绑定任务），10 发
/// </summary>
internal static class LeafAchievementSupply
{
    private sealed class Binding
    {
        public string Key { get; init; } = "";
        public string Name { get; init; } = "";
        public string Tpl { get; init; } = "";
        public double ShelfCount { get; init; }
        public string AchievementId { get; init; } = "";
        public string[] QuestIds { get; init; } = Array.Empty<string>();
    }

    private const string AchInheritorId = "65a0000000000000000004a0"; // 继承者（Aster 注册）
    private const string AchFireId = "65a0000000000000000004a1";      // 火种（Leaf 注册）
    private const string AchSeductiveId = "65a0000000000000000004a2"; // 靡靡之音（Leaf 注册）
    private const string AchFlowerRainId = "65a0000000000000000004a3"; // 繁花雨（Leaf 注册）
    private const string AchSeaSongId = "65a0000000000000000004a4";   // 沫染尘（Leaf 注册）
    private const string AchDeepSeaId = "65a0000000000000000004a5";    // 渊海歌（Leaf 注册）
    private const string AsterQuest40Id = "65a000000000000000000434"; // q40 春日
    private const string Quest264Id = "65a00000000000000000f07d"; // q264 般若
    private const string AsterQuest263Id = "65a00000000000000000043d"; // q263 靡靡之音
    private const string AsterQuest262Id = "65a00000000000000000043e"; // q262 繁花雨
    private const string AsterQuest260Id = "65a00000000000000000043f"; // q260 沫染尘
    private const string Quest261SeaSongId = "65a00000000000000000f07c"; // 渊海歌

    private static readonly Binding[] Bindings = new[]
    {
        new Binding
        {
            Key = "inheritor", Name = "继承者", Tpl = LeafTraderLoad.KnightAmmoTpl,
            ShelfCount = 120, AchievementId = AchInheritorId,
            QuestIds = new[] { AsterQuest40Id },
        },
        new Binding
        {
            Key = "fire", Name = "火种", Tpl = LeafTraderLoad.SunAmmoTpl,
            ShelfCount = 180, AchievementId = AchFireId,
            QuestIds = new[] { Quest264Id },
        },
        new Binding
        {
            Key = "seductive", Name = "靡靡之音", Tpl = LeafTraderLoad.ZeroAmmoTpl,
            ShelfCount = 40, AchievementId = AchSeductiveId,
            QuestIds = new[] { AsterQuest263Id },
        },
        new Binding
        {
            Key = "flowerrain", Name = "繁花雨", Tpl = LeafTraderLoad.FlowerRainAmmoTpl,
            ShelfCount = 180, AchievementId = AchFlowerRainId,
            QuestIds = new[] { AsterQuest262Id, AsterQuest260Id },
        },
        new Binding
        {
            Key = "seasong", Name = "沫染尘", Tpl = LeafTraderLoad.MoRanChenAmmoTpl,
            ShelfCount = 180, AchievementId = AchSeaSongId,
            QuestIds = new[] { Quest261SeaSongId },
        },
        new Binding
        {
            Key = "deepseasong", Name = "渊海歌", Tpl = LeafTraderLoad.JingYuanAmmoTpl,
            ShelfCount = 10, AchievementId = AchDeepSeaId,
            QuestIds = Array.Empty<string>(),
        },
    };

    private static readonly object AwardLock = new();
    private static Dictionary<string, List<string>>? _awards;

    private static string AwardsPath => IoPath.Combine(LeafSupplyAccess.SupplyDataDir, "_achievement_awards.json");

    // ==================== 发放记录（每档案每绑定只发一次） ====================

    private static Dictionary<string, List<string>> LoadAwards()
    {
        if (_awards != null)
        {
            return _awards;
        }
        try
        {
            if (!string.IsNullOrEmpty(LeafSupplyAccess.SupplyDataDir) && File.Exists(AwardsPath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(
                    File.ReadAllText(AwardsPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (loaded != null)
                {
                    _awards = loaded;
                    return _awards;
                }
            }
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] 成就供货发放记录读取失败: " + ex.Message);
        }
        _awards = new Dictionary<string, List<string>>();
        return _awards;
    }

    private static bool IsAwarded(Dictionary<string, List<string>> awards, MongoId sessionId, string key)
    {
        return awards.TryGetValue((string)sessionId, out List<string>? keys)
            && keys != null
            && keys.Contains(key, StringComparer.Ordinal);
    }

    private static void SaveAwards(Dictionary<string, List<string>> awards)
    {
        try
        {
            Directory.CreateDirectory(LeafSupplyAccess.SupplyDataDir);
            string json = JsonSerializer.Serialize(awards, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            File.WriteAllText(AwardsPath, json);
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] 成就供货发放记录保存失败: " + ex.Message);
        }
    }

    // ==================== 对外入口 ====================

    /// <summary>任务收敛/状态更新后（Converge 末尾）调用：按档案现有任务/成就状态补发缺的供货。</summary>
    internal static void ReconcilePmc(PmcData? pmc, MongoId? knownSessionId = null,
        IReadOnlyDictionary<MongoId, long>? extraAchievements = null)
    {
        if (pmc == null || string.IsNullOrEmpty(LeafSupplyAccess.SupplyDataDir))
        {
            return;
        }
        MongoId? sid = pmc.SessionId ?? knownSessionId;
        if (!sid.HasValue)
        {
            return;
        }
        try
        {
            lock (AwardLock)
            {
                Dictionary<string, List<string>> awards = LoadAwards();
                bool changed = false;
                foreach (Binding b in Bindings)
                {
                    if (IsAwarded(awards, sid.Value, b.Key))
                    {
                        continue;
                    }
                    if (!IsCompleted(pmc, b, extraAchievements))
                    {
                        continue;
                    }
                    if (!LeafSupplyAccess.GrantAchievementSupply(sid.Value, b.Tpl, b.ShelfCount))
                    {
                        continue;
                    }
                    if (!awards.TryGetValue((string)sid.Value, out List<string>? keys) || keys == null)
                    {
                        keys = new List<string>();
                        awards[(string)sid.Value] = keys;
                    }
                    keys.Add(b.Key);
                    changed = true;
                    LeafTraderLoad.Logger?.Info("[Leaf] 成就「" + b.Name + "」达成 → 供货 +" + b.ShelfCount.ToString("0")
                        + " 发（模板 " + b.Tpl + "）");
                }
                if (changed)
                {
                    SaveAwards(awards);
                }
            }
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] 成就供货核对失败: " + ex.Message);
        }
    }

    /// <summary>按档案 id 核对（打开 Leaf 货架前调用）。</summary>
    internal static void ReconcileForSession(MongoId sessionId)
    {
        if (string.IsNullOrEmpty(LeafSupplyAccess.SupplyDataDir))
        {
            return;
        }
        PmcData? pmc = LeafTraderLoad.ProfileHelper?.GetPmcProfile(sessionId);
        if (pmc != null)
        {
            ReconcilePmc(pmc, sessionId);
        }
    }

    /// <summary>
    /// 12.27：按本档案已有的成就供货发放记录，把曾经达成过的自定义成就补写回 pmc.Achievements。
    /// 用于修复“客户端藏身处解锁成就但未结束战局，随后服务端重启/转生导致服务端档案没有成就”的历史丢失。
    /// </summary>
    internal static void SyncAwardedAchievements(PmcData? pmc, MongoId? knownSessionId = null)
    {
        if (pmc == null || string.IsNullOrEmpty(LeafSupplyAccess.SupplyDataDir))
        {
            return;
        }
        MongoId? sid = pmc.SessionId ?? knownSessionId;
        if (!sid.HasValue)
        {
            return;
        }
        try
        {
            lock (AwardLock)
            {
                Dictionary<string, List<string>> awards = LoadAwards();
                if (!awards.TryGetValue((string)sid.Value, out List<string>? keys) || keys == null || keys.Count == 0)
                {
                    return;
                }
                foreach (Binding b in Bindings)
                {
                    if (!keys.Contains(b.Key, StringComparer.Ordinal))
                    {
                        continue;
                    }
                    LeafTraderLoad.WriteAchievementToProfile(pmc, b.AchievementId, b.Name);
                }
            }
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] 成就发放记录补写档案失败: " + ex.Message);
        }
    }

    /// <summary>战后成就同步时调用：同时检查本次上报的成就字典（此时 pmc.Achievements 可能还没写回）。</summary>
    internal static void ReconcileProfile(SptProfile? profile, IReadOnlyDictionary<MongoId, long>? postRaidAchievements)
    {
        if (profile == null || string.IsNullOrEmpty(LeafSupplyAccess.SupplyDataDir))
        {
            return;
        }
        PmcData? pmc = profile.CharacterData?.PmcData;
        if (pmc == null)
        {
            return;
        }
        MongoId? sid = profile.ProfileInfo?.ProfileId ?? pmc.SessionId;
        ReconcilePmc(pmc, sid, postRaidAchievements);
    }

    private static bool IsCompleted(PmcData pmc, Binding b, IReadOnlyDictionary<MongoId, long>? extraAchievements)
    {
        if (pmc.Achievements != null && pmc.Achievements.ContainsKey(new MongoId(b.AchievementId)))
        {
            return true;
        }
        if (extraAchievements != null && extraAchievements.ContainsKey(new MongoId(b.AchievementId)))
        {
            return true;
        }
        if (pmc.Quests != null)
        {
            foreach (QuestStatus q in pmc.Quests)
            {
                if (q.Status != QuestStatusEnum.Success)
                {
                    continue;
                }
                string qid = (string)q.QId;
                for (int i = 0; i < b.QuestIds.Length; i++)
                {
                    if (string.Equals(qid, b.QuestIds[i], StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }
}

/// <summary>
/// 战后成就同步后缀：LocationLifecycleService.ProcessAchievementRewards(SptProfile, Dictionary&lt;MongoId,long&gt;)。
/// 客户端把本局新解锁的成就随 EndLocalRaid 上报，这里对新成就里命中的绑定补发供货（与任务侧共用发放记录去重）。
/// </summary>
public class LeafAchievementRewardPatch : AbstractPatch
{
    public LeafAchievementRewardPatch() : base("leaf.achievement.supply")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(LocationLifecycleService).GetMethod("ProcessAchievementRewards",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[]
            {
                typeof(SptProfile),
                typeof(Dictionary<MongoId, long>)
            }, null);
    }

    [PatchPostfix]
    private static void Postfix(SptProfile fullProfile, Dictionary<MongoId, long> postRaidAchievements)
    {
        LeafAchievementSupply.ReconcileProfile(fullProfile, postRaidAchievements);
    }
}