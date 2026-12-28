using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Generators.Loot;

namespace LeafTrader;

/// <summary>
/// v2.4.7 对齐 Aster（ExcludeAsterLootPatch）：Leaf 专属物品加入随机战利品池黑名单，
/// 空投 / 随机容器 / 合作撤离奖励都不会刷出。自定义模板不在客户端战利品节点树里，
/// 被随机池刷出会导致战局加载报 "node for item id … is null" 与图标渲染异常，
/// 也是"任务结束后对讲机还在出现"的另一来源（固定刷点之外的随机冒出）。
/// </summary>
public class LeafExcludeLootPatch : AbstractPatch
{
    private static readonly HashSet<MongoId> LeafExclusiveTpls = new HashSet<MongoId>
    {
        // 伊森线对话记录 / 章节字条（笔记纸张类）
        new MongoId(LeafTraderLoad.LeafNoteTpl),
        new MongoId(LeafTraderLoad.LeafNote2Tpl),
        new MongoId(LeafTraderLoad.LeafRecord2Tpl),
        new MongoId(LeafTraderLoad.LeafHandoverTpl),
        new MongoId(LeafTraderLoad.LeafEthanNoteTpl),
        new MongoId(LeafTraderLoad.LeafTerraNoteTpl),
        new MongoId(LeafTraderLoad.LeafEthanLastNoteTpl),
        // 伊森信物五件（特殊基底）
        new MongoId(LeafTraderLoad.LeafRelicEyeTpl),
        new MongoId(LeafTraderLoad.LeafRelicHeartTpl),
        new MongoId(LeafTraderLoad.LeafRelicTearTpl),
        new MongoId(LeafTraderLoad.LeafRelicScaleTpl),
        new MongoId(LeafTraderLoad.LeafRelicHornTpl),
        // v2.3.0：Lantern 字条 + 两剂血清
        new MongoId(LeafTraderLoad.LanternNoteTpl),
        new MongoId(LeafTraderLoad.SerumType2Tpl),
        new MongoId(LeafTraderLoad.SerumLegacyTpl),
        // v2.4.0：改造过的对讲机
        new MongoId(LeafTraderLoad.LanternRadioTpl),
        // 12.17 新专属物品（f0a1~f0a7）：4型血清 / 三盘录像带 / 安全箱 / Lantern字条2 / 燃料桶
        new MongoId("65a00000000000000000f0a1"),
        new MongoId("65a00000000000000000f0a2"),
        new MongoId("65a00000000000000000f0a3"),
        new MongoId("65a00000000000000000f0a4"),
        new MongoId("65a00000000000000000f0a5"),
        new MongoId("65a00000000000000000f0a6"),
        new MongoId("65a00000000000000000f0a7"),
        // 伊森线普通剧情字条：不知谁写下的字条
        new MongoId("65a00000000000000000f0a8"),
        // 成就奖励子弹：骑士（自定义材质）
        new MongoId(LeafTraderLoad.KnightAmmoTpl),
        // 成就奖励子弹：烈阳（自定义材质）
        new MongoId(LeafTraderLoad.SunAmmoTpl),
        // 成就奖励子弹：零号（自定义材质）
        new MongoId(LeafTraderLoad.ZeroAmmoTpl),
        // 成就奖励子弹：繁花雨（自定义材质）
        new MongoId(LeafTraderLoad.FlowerRainAmmoTpl),
        // 成就奖励子弹：沫染尘（自定义材质）
        new MongoId(LeafTraderLoad.MoRanChenAmmoTpl),
        // 成就奖励子弹：景原（自定义材质）
        new MongoId(LeafTraderLoad.JingYuanAmmoTpl),
    };

    public LeafExcludeLootPatch() : base("leaf.loot.exclude")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(LootGenerator).GetMethod("GetItemRewardPool", BindingFlags.Instance | BindingFlags.NonPublic, null, new[]
        {
            typeof(HashSet<MongoId>),
            typeof(HashSet<MongoId>),
            typeof(bool),
            typeof(bool),
            typeof(bool)
        }, null);
    }

    [PatchPrefix]
    private static void Prefix(HashSet<MongoId> itemTplBlacklist)
    {
        itemTplBlacklist.UnionWith(LeafExclusiveTpls);
    }
}
