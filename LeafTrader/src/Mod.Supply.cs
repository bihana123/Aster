using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Json;
using IoPath = System.IO.Path;

namespace LeafTrader;

/// <summary>
/// v2.3.0 寄卖供货（从 Aster v4.9.x 整套迁移）：卖给 Leaf 的物品按手册价×1.2 重新上架，
/// 每卖出 1 件可回购 stockMultiplier 件（默认 3）。原 Aster 侧该功能已停用。
///
/// 与服务端交互的三条链路：
///   1) 卖出捕获（TradeHelper.SellItem 前缀/后缀）——校验并暂存完整物品树，成交后登记寄卖位；
///   2) 货架同步（TraderAssortHelper.GetAssort 前缀）——每次打开 Leaf 货架前，回收旧条目并按当前档案寄卖单重新注入；
///   3) HTTP 路由（HttpRouter.CanHandle 后置 / GetResponseObjectAsync 前置）——/leaf-supply/list 与 /leaf-supply/remove/&lt;entryId&gt;。
/// 落盘：&lt;Leaf mod&gt;/supply_data/&lt;档案id&gt;.json（每档案一份）。
/// </summary>
internal static class LeafSupplyAccess
{
    internal static string LeafTraderId = LeafTraderLoad.TraderId;

    internal static bool SupplyEnabled = true;
    internal static double SupplyBuybackMultiplier = 1.2;
    internal static double SupplyStockMultiplier = 3.0;
    internal static int SupplyMaxEntries = 100;
    internal static List<string> SupplyBlacklistTpls = new();
    internal static string SupplyDataDir = "";
    internal static HttpResponseUtil? HttpResponder;
    internal static JsonUtil? Json;

    /// <summary>货架自售商品（寄卖黑名单：Leaf 货架已有的东西不再回供）。Leaf 无自营商品，正常为空。</summary>
    internal static readonly HashSet<MongoId> BaseShopTpls = new();
    /// <summary>当前已注入货架的供货条目（根+子件）</summary>
    internal static readonly HashSet<MongoId> ActiveSupplyItemIds = new();
    /// <summary>档案id → 寄卖单</summary>
    internal static readonly Dictionary<MongoId, List<SupplyEntry>> SupplyRegistries = new();
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<MongoId, List<StashedSale>> PendingSales = new();

    /// <summary>回购价基准货币：卢布</summary>
    private const string RoubleTpl = "5449016a4bdc2d6f028b456f";

    internal sealed class SupplyEntry
    {
        public MongoId EntryId { get; set; }
        public string RootTpl { get; set; } = "";
        public double Count { get; set; }
        public string Signature { get; set; } = "";
        public List<SupplyPart> Parts { get; set; } = new();
    }

    internal sealed class SupplyPart
    {
        public string Tpl { get; set; } = "";
        public string SlotId { get; set; } = "";
        public int ParentIndex { get; set; }
    }

    internal sealed class StashedSale
    {
        public Item Root = new Item { Id = new MongoId() };
        public List<Item> Tree = new List<Item>();
        public double Count;
    }

    private sealed class SupplyEntryDto
    {
        public string entryId { get; set; } = "";
        public string rootTpl { get; set; } = "";
        public double count { get; set; }
        public string signature { get; set; } = "";
        public List<SupplyPartDto> parts { get; set; } = new();
    }

    private sealed class SupplyPartDto
    {
        public string tpl { get; set; } = "";
        public string slotId { get; set; } = "";
        public int parentIndex { get; set; }
    }

    private static readonly System.Text.Json.JsonSerializerOptions SupplyJsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // ==================== 寄卖单载入 / 保存 ====================

    private static List<SupplyEntry> GetRegistry(MongoId sessionId)
    {
        if (SupplyRegistries.TryGetValue(sessionId, out List<SupplyEntry>? reg))
        {
            return reg!;
        }
        List<SupplyEntry> loaded = new List<SupplyEntry>();
        try
        {
            string path = IoPath.Combine(SupplyDataDir, sessionId + ".json");
            if (SupplyDataDir != "" && File.Exists(path))
            {
                var dtos = System.Text.Json.JsonSerializer.Deserialize<List<SupplyEntryDto>>(File.ReadAllText(path), SupplyJsonOpts);
                if (dtos != null)
                {
                    foreach (var dto in dtos)
                    {
                        var entry = new SupplyEntry
                        {
                            EntryId = new MongoId(dto.entryId),
                            RootTpl = dto.rootTpl,
                            Count = dto.count,
                            Signature = dto.signature
                        };
                        foreach (var pd in dto.parts)
                        {
                            entry.Parts.Add(new SupplyPart { Tpl = pd.tpl, SlotId = pd.slotId, ParentIndex = pd.parentIndex });
                        }
                        loaded.Add(entry);
                    }
                    LeafTraderLoad.Logger?.Info("[Leaf] 供货单载入: " + sessionId + "（" + loaded.Count + " 位）");
                }
            }
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] 供货单载入失败: " + ex.Message);
        }
        // 旧格式迁移：剔除弹夹内子弹（cartridges 子件）并重排父引用、重导结构签名、合并同签名条目
        bool migrated = false;
        foreach (SupplyEntry e in loaded)
        {
            migrated |= NormalizeLoadedEntry(e);
        }
        for (int i = loaded.Count - 1; i > 0; i--)
        {
            for (int j = 0; j < i; j++)
            {
                if (loaded[j].Signature == loaded[i].Signature)
                {
                    loaded[j].Count += loaded[i].Count;
                    loaded.RemoveAt(i);
                    migrated = true;
                    break;
                }
            }
        }
        if (migrated && SupplyDataDir != "")
        {
            SaveRegistry(sessionId, loaded);
            LeafTraderLoad.Logger?.Info("[Leaf] 供货单迁移: 已剔除弹夹内子弹子件并重排（" + loaded.Count + " 位）");
        }
        SupplyRegistries[sessionId] = loaded;
        return loaded;
    }

    private static bool NormalizeLoadedEntry(SupplyEntry entry)
    {
        bool changed = false;
        if (entry.Parts.Any(p => string.Equals(p.SlotId, "cartridges", StringComparison.Ordinal)))
        {
            var kept = new List<SupplyPart>();
            var remap = new Dictionary<int, int>();
            for (int i = 0; i < entry.Parts.Count; i++)
            {
                if (string.Equals(entry.Parts[i].SlotId, "cartridges", StringComparison.Ordinal)) continue;
                remap[i + 1] = kept.Count + 1;
                kept.Add(entry.Parts[i]);
            }
            foreach (SupplyPart p in kept)
            {
                if (p.ParentIndex != 0)
                {
                    p.ParentIndex = remap.TryGetValue(p.ParentIndex, out int np) ? np : 0;
                }
            }
            entry.Parts = kept;
            changed = true;
        }
        var sb = new System.Text.StringBuilder(entry.RootTpl);
        for (int i = 0; i < entry.Parts.Count; i++)
        {
            SupplyPart p = entry.Parts[i];
            sb.Append('|').Append(i + 1).Append(':').Append(p.ParentIndex).Append(':').Append(p.SlotId).Append(':').Append(p.Tpl);
        }
        string sig = sb.ToString();
        if (sig != entry.Signature)
        {
            entry.Signature = sig;
            changed = true;
        }
        return changed;
    }

    private static void SaveRegistry(MongoId sessionId, List<SupplyEntry> registry)
    {
        try
        {
            Directory.CreateDirectory(SupplyDataDir);
            string path = IoPath.Combine(SupplyDataDir, sessionId + ".json");
            var dtos = registry.Select(e => new SupplyEntryDto
            {
                entryId = (string)e.EntryId,
                rootTpl = e.RootTpl,
                count = e.Count,
                signature = e.Signature,
                parts = e.Parts.Select(p => new SupplyPartDto { tpl = p.Tpl, slotId = p.SlotId, parentIndex = p.ParentIndex }).ToList()
            }).ToList();
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(dtos, SupplyJsonOpts));
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] 供货单保存失败: " + ex.Message);
        }
    }

    // ==================== 卖出捕获 ====================

    /// <summary>卖出前缀：校验黑名单/寄卖位并暂存完整物品树，违规时拒绝整笔交易</summary>
    internal static bool TryCaptureSale(
        SPTarkov.Server.Core.Models.Eft.Common.PmcData profile,
        SPTarkov.Server.Core.Models.Eft.Trade.ProcessSellTradeRequestData sellRequest,
        MongoId sessionId,
        SPTarkov.Server.Core.Models.Eft.ItemEvent.ItemEventRouterResponse output)
    {
        if (!IsSupplyEnabled() || sellRequest.TransactionId != new MongoId(LeafTraderId))
        {
            return true;
        }
        List<Item>? items = profile.Inventory?.Items;
        if (items == null)
        {
            return true;
        }
        List<SupplyEntry> registry = GetRegistry(sessionId);
        List<StashedSale> stashed = new List<StashedSale>();
        foreach (SPTarkov.Server.Core.Models.Eft.Trade.SoldItem si in sellRequest.Items ?? new List<SPTarkov.Server.Core.Models.Eft.Trade.SoldItem>())
        {
            MongoId id = new MongoId(Regex.Replace(si.Id, "\\s+", ""));
            Item? root = items.FirstOrDefault(x => x.Id == id);
            if (root == null)
            {
                return true; // 物品不存在，交给原流程报错
            }
            List<Item> tree = SPTarkov.Server.Core.Extensions.ItemExtensions.GetItemWithChildren(items, root.Id, false)?.ToList() ?? new List<Item> { root };
            string? err = ValidateConsign(root, tree, registry);
            if (err != null)
            {
                LeafTraderLoad.Logger?.Warning("[Leaf] 寄卖拒绝: " + err + " (tpl " + root.Template + ")");
                HttpResponder!.AppendErrorToOutput(output, "[Leaf] " + err, BackendErrorCodes.UnknownError);
                return false; // 拒绝整笔交易，物品保留在背包
            }
            stashed.Add(new StashedSale { Root = root, Tree = tree, Count = si.Count ?? 1 });
        }
        PendingSales[sessionId] = stashed;
        return true;
    }

    /// <summary>卖出后缀：出售成功 → 登记寄卖位（同结构物品累加数量）</summary>
    internal static void FinalizeSaleCapture(MongoId sessionId)
    {
        if (!PendingSales.TryRemove(sessionId, out List<StashedSale>? stashed) || stashed == null)
        {
            return;
        }
        List<SupplyEntry> registry = GetRegistry(sessionId);
        bool changed = false;
        foreach (StashedSale s in stashed)
        {
            string tpl = (string)s.Root.Template;
            string sig = BuildSignature(s.Tree, tpl);
            SupplyEntry? entry = registry.FirstOrDefault(e => e.Signature == sig);
            if (entry == null)
            {
                var parts = new List<SupplyPart>();
                var idx2 = new Dictionary<MongoId, int> { [s.Root.Id] = 0 };
                var ordered2 = new List<Item> { s.Root };
                bool added2 = true;
                while (added2)
                {
                    added2 = false;
                    foreach (Item it2 in s.Tree)
                    {
                        if (idx2.ContainsKey(it2.Id) || it2.ParentId == null || !idx2.TryGetValue(new MongoId(it2.ParentId), out int _)) continue;
                        // 弹夹里的子弹一律剔除——寄卖只上干净的空弹夹
                        if (string.Equals(it2.SlotId, "cartridges", StringComparison.Ordinal)) continue;
                        idx2[it2.Id] = ordered2.Count;
                        ordered2.Add(it2);
                        added2 = true;
                    }
                }
                for (int pi = 1; pi < ordered2.Count; pi++)
                {
                    int pp = 0;
                    if (ordered2[pi].ParentId != null) idx2.TryGetValue(new MongoId(ordered2[pi].ParentId), out pp);
                    parts.Add(new SupplyPart { Tpl = (string)ordered2[pi].Template, SlotId = ordered2[pi].SlotId ?? "", ParentIndex = pp });
                }
                MongoId entryId = NewSupplyEntryId(sessionId, sig);
                entry = new SupplyEntry { EntryId = entryId, RootTpl = tpl, Count = 0, Signature = sig, Parts = parts };
                registry.Add(entry);
            }
            entry.Count += s.Count;
            changed = true;
            LeafTraderLoad.Logger?.Info("[Leaf] 寄卖登记: " + tpl + " +" + s.Count.ToString("0") + "（合计 " + entry.Count.ToString("0") + "）");
        }
        if (changed)
        {
            SaveRegistry(sessionId, registry);
        }
    }

    /// <summary>
    /// 成就奖励供货注入：把指定模板按“货架可见数量”写入该档案的供货单，
    /// 下次打开 Leaf 货架时由 SyncSupplyAssort 自动上架（售价 = 手册价 × 回购倍率）。
    /// 例：KnightAmmoTpl 120 发 → 货架上出现 120 发骑士子弹。
    /// </summary>
    internal static bool GrantAchievementSupply(MongoId sessionId, string tpl, double shelfCount)
    {
        if (!SupplyEnabled || shelfCount <= 0)
        {
            return false;
        }
        List<SupplyEntry> registry = GetRegistry(sessionId);
        string sig = tpl;
        SupplyEntry? entry = registry.FirstOrDefault(e => e.Signature == sig);
        if (entry == null)
        {
            entry = new SupplyEntry
            {
                EntryId = NewSupplyEntryId(sessionId, sig),
                RootTpl = tpl,
                Count = 0,
                Signature = sig,
                Parts = new List<SupplyPart>()
            };
            registry.Add(entry);
        }
        double mult = SupplyStockMultiplier > 0 ? SupplyStockMultiplier : 1.0;
        entry.Count += shelfCount / mult;
        SaveRegistry(sessionId, registry);
        LeafTraderLoad.Logger?.Info("[Leaf] 成就供货注入: " + tpl + "，货架目标 " + shelfCount.ToString("0") + " 发（供货单累计 " + entry.Count.ToString("0.##") + "）");
        return true;
    }

    private static string? ValidateConsign(Item root, List<Item> tree, List<SupplyEntry> registry)
    {
        string tpl = (string)root.Template;
        if (BaseShopTpls.Contains(new MongoId(tpl)))
        {
            return "这件东西 Leaf 的货架上已经有了。";
        }
        if (SupplyBlacklistTpls.Contains(tpl))
        {
            return "这件物品不接受寄卖。";
        }
        string sig = BuildSignature(tree, tpl);
        if (!registry.Any(e => e.Signature == sig) && registry.Count >= SupplyMaxEntries)
        {
            return "寄卖位已满（" + SupplyMaxEntries + " 个）。";
        }
        return null;
    }

    /// <summary>结构签名：同配置物品（无子件按 tpl，枪械按树形结构+tpl）归并为同一供货位累加数量</summary>
    private static string BuildSignature(List<Item> tree, string rootTpl)
    {
        Item root = tree[0];
        var ordered = new List<Item> { root };
        var idx = new Dictionary<MongoId, int> { [root.Id] = 0 };
        bool added = true;
        while (added)
        {
            added = false;
            foreach (Item it in tree)
            {
                if (idx.ContainsKey(it.Id) || it.ParentId == null || !idx.TryGetValue(new MongoId(it.ParentId), out int _))
                {
                    continue;
                }
                if (string.Equals(it.SlotId, "cartridges", StringComparison.Ordinal))
                {
                    continue;
                }
                idx[it.Id] = ordered.Count;
                ordered.Add(it);
                added = true;
            }
        }
        var sb = new System.Text.StringBuilder(rootTpl);
        for (int i = 1; i < ordered.Count; i++)
        {
            Item it = ordered[i];
            int pidx = idx.TryGetValue(it.ParentId ?? default, out int pi) ? pi : -1;
            sb.Append('|').Append(i).Append(':').Append(pidx).Append(':').Append(it.SlotId ?? "").Append(':').Append((string)it.Template);
        }
        return sb.ToString();
    }

    /// <summary>供货条目 id：档案id + 结构签名 哈希（65b 段，与 Leaf 自身 65a/65f 池隔离；内容不变则 id 稳定）</summary>
    private static MongoId NewSupplyEntryId(MongoId sessionId, string signature)
    {
        using System.Security.Cryptography.SHA1 sha = System.Security.Cryptography.SHA1.Create();
        byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes((string)sessionId + "|" + signature));
        string hex = Convert.ToHexString(hash)[..6].ToLowerInvariant();
        return new MongoId("65b000000000000000" + hex);
    }

    // ==================== 货架注入 ====================

    /// <summary>货架供货同步：回收旧条目 → 按当前档案寄卖单重新注入（每次打开 Leaf 货架前调用）</summary>
    internal static void SyncSupplyAssort(MongoId sessionId, Trader trader)
    {
        if (trader.Assort?.Items == null)
        {
            return;
        }
        foreach (MongoId id in ActiveSupplyItemIds)
        {
            trader.Assort.Items.RemoveAll(x => x.Id == id);
            trader.Assort.BarterScheme.Remove(id);
            trader.Assort.LoyalLevelItems.Remove(id);
        }
        ActiveSupplyItemIds.Clear();
        if (!IsSupplyEnabled())
        {
            return;
        }
        // 成就奖励供货：打开货架前兜底核对（刚达成还在本局未上报/旧档补发），保证本次上架就包含
        LeafAchievementSupply.ReconcileForSession(sessionId);
        List<SupplyEntry> registry = GetRegistry(sessionId);
        // 同一货架内 item id 必须全局唯一，否则客户端 Assortment 反序列化直接失败
        var usedIds = new HashSet<MongoId>(trader.Assort.Items.Select(x => x.Id));
        foreach (SupplyEntry entry in registry)
        {
            if (entry.Count <= 0 || !LeafTraderLoad.TemplateTable!.Items.TryGetValue(new MongoId(entry.RootTpl), out TemplateItem? ti))
            {
                continue;
            }
            // 回供库存 = 累计卖出数 × stockMultiplier（卖一件可买 N 件）
            int stocked = (int)Math.Max(1, Math.Round(entry.Count * SupplyStockMultiplier));
            // JSON 往返创建 Item，保证内部字段正确初始化
            var rootUpd = new Dictionary<string, object>
            {
                ["UnlimitedCount"] = false,
                ["StackObjectsCount"] = (double)stocked,
                ["BuyRestrictionMax"] = (double)Math.Clamp(stocked, 1.0, int.MaxValue),
                ["BuyRestrictionCurrent"] = 0.0
            };
            // 只有真正可维修（耐久 > 0）的物品才写 Repairable，零耐久头盔/面罩/挂具会被客户端报组件缺失
            if (ti.Properties?.MaxDurability is double maxDur && maxDur > 0)
            {
                rootUpd["Repairable"] = new Dictionary<string, object> { ["MaxDurability"] = maxDur, ["Durability"] = maxDur };
            }
            // 只有带开火模式数组的武器才写 FireMode
            var fireTypes = ti.Properties?.WeapFireType;
            if (fireTypes != null && fireTypes.Count > 0)
            {
                rootUpd["FireMode"] = new Dictionary<string, object>
                {
                    ["FireMode"] = fireTypes.Contains("single") ? "single" : fireTypes.First()
                };
            }
            var rootData = new Dictionary<string, object>
            {
                ["_id"] = (string)entry.EntryId,
                ["_tpl"] = entry.RootTpl,
                ["parentId"] = "hideout",
                ["slotId"] = "hideout",
                ["upd"] = rootUpd
            };
            string rootJson = Json!.Serialize(rootData, false);
            Item? root = Json!.Deserialize<Item>(rootJson);
            if (root == null)
            {
                continue;
            }
            var items = new List<Item> { root };
            for (int pi = 0; pi < entry.Parts.Count; pi++)
            {
                var part = entry.Parts[pi];
                if (string.Equals(part.SlotId, "cartridges", StringComparison.Ordinal)) continue;
                string parentStr = part.ParentIndex == 0
                    ? (string)entry.EntryId
                    : GenerateSupplyChildId(entry.EntryId, part.ParentIndex - 1);
                var childData = new Dictionary<string, object>
                {
                    ["_id"] = GenerateSupplyChildId(entry.EntryId, pi),
                    ["_tpl"] = part.Tpl,
                    ["parentId"] = parentStr,
                    ["slotId"] = part.SlotId
                };
                string childJson = Json!.Serialize(childData, false);
                Item? child = Json!.Deserialize<Item>(childJson);
                if (child != null)
                {
                    items.Add(child);
                }
            }
            // 冲突兜底：跳过该条目，绝不让一个坏 id 拖垮整张货架
            bool idConflict = false;
            foreach (Item it in items)
            {
                if (!usedIds.Add(it.Id))
                {
                    idConflict = true;
                    break;
                }
            }
            if (idConflict)
            {
                LeafTraderLoad.Logger?.Warning("[Leaf] 供货条目 id 冲突，已跳过: " + (string)entry.EntryId + " (tpl " + entry.RootTpl + ")");
                continue;
            }
            double basePrice = 0;
            if (LeafTraderLoad.TemplateTable.Handbook?.Items != null)
            {
                HandbookItem? rh = LeafTraderLoad.TemplateTable.Handbook.Items.FirstOrDefault(x => x.Id == root.Template);
                if (rh?.Price is double rp) basePrice += rp;
                foreach (SupplyPart part in entry.Parts)
                {
                    if (string.Equals(part.SlotId, "cartridges", StringComparison.Ordinal)) continue;
                    HandbookItem? ph = LeafTraderLoad.TemplateTable.Handbook.Items.FirstOrDefault(x => x.Id == new MongoId(part.Tpl));
                    if (ph?.Price is double pp) basePrice += pp;
                }
            }
            double price = Math.Max(1.0, Math.Ceiling(basePrice * SupplyBuybackMultiplier));
            trader.Assort.Items.AddRange(items);
            trader.Assort.BarterScheme[entry.EntryId] = new List<List<BarterScheme>>
            {
                new List<BarterScheme>
                {
                    new BarterScheme { Count = price, Template = new MongoId(RoubleTpl) }
                }
            };
            trader.Assort.LoyalLevelItems[entry.EntryId] = 1;
            foreach (Item it in items)
            {
                ActiveSupplyItemIds.Add(it.Id);
            }
        }
        // 供货条目排在货架最前面
        if (ActiveSupplyItemIds.Count > 0)
        {
            var supplyFirst = trader.Assort.Items.Where(x => ActiveSupplyItemIds.Contains(x.Id)).ToList();
            var rest = trader.Assort.Items.Where(x => !ActiveSupplyItemIds.Contains(x.Id)).ToList();
            trader.Assort.Items.Clear();
            trader.Assort.Items.AddRange(supplyFirst);
            trader.Assort.Items.AddRange(rest);
        }
    }

    /// <summary>子件 id 由完整条目 id + 序号哈希生成，避免不同条目前缀相同导致客户端整张货架加载失败</summary>
    private static string GenerateSupplyChildId(MongoId entryId, int index)
    {
        using System.Security.Cryptography.SHA1 sha = System.Security.Cryptography.SHA1.Create();
        byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes((string)entryId + "|child|" + index));
        return "65b" + Convert.ToHexString(hash)[..21].ToLowerInvariant();
    }

    internal static bool IsSupplyEnabled()
    {
        return SupplyEnabled && HttpResponder != null && Json != null && SupplyDataDir != "";
    }

    // ==================== 路由应答 ====================

    internal static string RemoveSupplyEntry(MongoId sessionId, string entryId)
    {
        List<SupplyEntry> registry = GetRegistry(sessionId);
        SupplyEntry? entry = registry.FirstOrDefault(e => (string)e.EntryId == entryId);
        if (entry == null)
        {
            return "{\"ok\":false,\"error\":\"not found\"}";
        }
        registry.Remove(entry);
        SaveRegistry(sessionId, registry);
        // 不从 ActiveSupplyItemIds 移除——留给下次 SyncSupplyAssort 统一从货架回收
        LeafTraderLoad.Logger?.Info("[Leaf] 寄卖删除: " + entry.RootTpl + "（剩余 " + registry.Count + " 位）");
        return "{\"ok\":true}";
    }

    internal static string ListSupplyEntries(MongoId sessionId)
    {
        List<SupplyEntry> registry = GetRegistry(sessionId);
        var sb = new System.Text.StringBuilder("{\"ok\":true,\"entries\":[");
        bool first = true;
        foreach (SupplyEntry e in registry)
        {
            if (e.Count <= 0)
            {
                continue;
            }
            if (!first)
            {
                sb.Append(',');
            }
            first = false;
            sb.Append("{\"id\":\"").Append((string)e.EntryId)
                .Append("\",\"tpl\":\"").Append(e.RootTpl)
                .Append("\",\"count\":").Append((int)Math.Ceiling(e.Count)).Append('}');
        }
        sb.Append("]}");
        return sb.ToString();
    }
}

/// <summary>
/// 卖出捕获补丁（Aster AsterSellCapturePatch 同款）：拦截"卖给 Leaf"的交易，
/// 前缀校验黑名单并暂存完整物品树（违规拒绝整笔），后缀在成交后登记寄卖位。
/// 注意：新运行服 SellItem 多了 profileToReceiveMoney 参数，这里按名字取，不参与逻辑。
/// </summary>
public class LeafSellCapturePatch : AbstractPatch
{
    public LeafSellCapturePatch() : base("leaf.supply.sellcapture")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return AccessTools.Method(typeof(SPTarkov.Server.Core.Helpers.Commerce.TradeHelper), "SellItem");
    }

    [PatchPrefix]
    private static bool Prefix(
        SPTarkov.Server.Core.Models.Eft.Common.PmcData profileWithItemsToSell,
        SPTarkov.Server.Core.Models.Eft.Common.PmcData profileToReceiveMoney,
        SPTarkov.Server.Core.Models.Eft.Trade.ProcessSellTradeRequestData sellRequest,
        MongoId sessionId,
        SPTarkov.Server.Core.Models.Eft.ItemEvent.ItemEventRouterResponse output)
    {
        try
        {
            return LeafSupplyAccess.TryCaptureSale(profileWithItemsToSell, sellRequest, sessionId, output);
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Error("[Leaf] 寄卖捕获失败: " + ex.Message);
            return true;
        }
    }

    [PatchPostfix]
    private static void Postfix(MongoId sessionId)
    {
        try
        {
            LeafSupplyAccess.FinalizeSaleCapture(sessionId);
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Error("[Leaf] 寄卖登记失败: " + ex.Message);
        }
    }
}

/// <summary>货架显示补丁：每次打开 Leaf 货架前，按当前档案寄卖单回收并重新注入供货条目。</summary>
public class LeafStockDisplayPatch : AbstractPatch
{
    public LeafStockDisplayPatch() : base("leaf.supply.display")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(SPTarkov.Server.Core.Helpers.Traders.TraderAssortHelper).GetMethod("GetAssort", new[]
        {
            typeof(MongoId), typeof(MongoId), typeof(bool)
        });
    }

    [PatchPrefix]
    private static void Prefix(MongoId sessionId, MongoId traderId)
    {
        try
        {
            if (traderId == new MongoId(LeafSupplyAccess.LeafTraderId))
            {
                Trader? trader = LeafTraderLoad.Traders?.GetTrader(new MongoId(LeafSupplyAccess.LeafTraderId));
                if (trader != null)
                {
                    LeafSupplyAccess.SyncSupplyAssort(sessionId, trader);
                }
            }
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] LeafStockDisplayPatch failed: " + ex.Message);
        }
    }
}

/// <summary>路由放行：/leaf-supply/ 前缀不在 SPT 原生路由表里，CanHandle 后置放行，否则监听器直接 404。</summary>
public class LeafSupplyRoutePatch : AbstractPatch
{
    public LeafSupplyRoutePatch() : base("leaf.supply.route")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(HttpRouter).GetMethod("CanHandle", new[] { typeof(Microsoft.AspNetCore.Http.HttpContext) });
    }

    [PatchPostfix]
    private static void Postfix(Microsoft.AspNetCore.Http.HttpContext context, ref bool __result)
    {
        try
        {
            string? path = context?.Request?.Path.Value;
            if (path != null && path.StartsWith("/leaf-supply/", StringComparison.Ordinal))
            {
                __result = true;
            }
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] supply route CanHandle failed: " + ex.Message);
        }
    }
}

/// <summary>路由应答：/leaf-supply/list 列出当前档案寄卖条目；/leaf-supply/remove/&lt;entryId&gt; 下架。</summary>
public class LeafSupplyRemovePatch : AbstractPatch
{
    private static readonly Regex EntryIdPattern = new Regex("^[0-9a-f]{24}$", RegexOptions.Compiled);

    public LeafSupplyRemovePatch() : base("leaf.supply.remove")
    {
    }

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(HttpRouter).GetMethod("GetResponseObjectAsync");
    }

    [PatchPrefix]
    private static bool Prefix(Microsoft.AspNetCore.Http.HttpRequest req, MongoId sessionID, ref System.Threading.Tasks.ValueTask<object?> __result)
    {
        try
        {
            string? path = req?.Path.Value;
            if (path == null || !path.StartsWith("/leaf-supply/", StringComparison.Ordinal))
            {
                return true; // 非 leaf-supply 请求，走原路由
            }
            if (sessionID == MongoId.Empty())
            {
                __result = System.Threading.Tasks.ValueTask.FromResult<object?>("{\"ok\":false,\"error\":\"no session\"}");
                return false;
            }
            if (path.Equals("/leaf-supply/list", StringComparison.Ordinal))
            {
                __result = System.Threading.Tasks.ValueTask.FromResult<object?>(LeafSupplyAccess.ListSupplyEntries(sessionID));
                return false;
            }
            if (!path.StartsWith("/leaf-supply/remove/", StringComparison.Ordinal))
            {
                LeafTraderLoad.Logger?.Warning("[Leaf] /leaf-supply 未知端点: " + path);
                __result = System.Threading.Tasks.ValueTask.FromResult<object?>("{\"ok\":false,\"error\":\"unknown endpoint\"}");
                return false;
            }
            string entryId = path.Substring("/leaf-supply/remove/".Length).Trim().ToLowerInvariant();
            if (!EntryIdPattern.IsMatch(entryId))
            {
                __result = System.Threading.Tasks.ValueTask.FromResult<object?>("{\"ok\":false,\"error\":\"bad entryId\"}");
                return false;
            }
            __result = System.Threading.Tasks.ValueTask.FromResult<object?>(LeafSupplyAccess.RemoveSupplyEntry(sessionID, entryId));
            return false;
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Error("[Leaf] /leaf-supply 处理失败: " + ex.Message);
            __result = System.Threading.Tasks.ValueTask.FromResult<object?>("{\"ok\":false,\"error\":\"server error\"}");
            return false;
        }
    }
}

/// <summary>寄卖供货配置（data/supply_config.json，缺省即启用）。</summary>
internal static class LeafSupplyConfig
{
    internal static void Load(string modFolder)
    {
        LeafSupplyAccess.SupplyDataDir = IoPath.Combine(modFolder, "supply_data");
        bool enabled = true;
        double mult = 1.2;
        double stockMult = 3.0;
        int maxEntries = 100;
        List<string> blacklist = new List<string>();
        try
        {
            string p = IoPath.Combine(modFolder, "data", "supply_config.json");
            if (File.Exists(p))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p), new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var root = doc.RootElement;
                if (root.TryGetProperty("enabled", out var en)) enabled = en.GetBoolean();
                if (root.TryGetProperty("buybackPriceMultiplier", out var bm)) { double m = bm.GetDouble(); if (m > 0) mult = m; }
                if (root.TryGetProperty("stockMultiplier", out var sm)) { double m = sm.GetDouble(); if (m > 0) stockMult = m; }
                if (root.TryGetProperty("maxEntriesPerProfile", out var mx)) { int n = mx.GetInt32(); if (n > 0) maxEntries = n; }
                if (root.TryGetProperty("blacklistTpls", out var bl) && bl.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var it in bl.EnumerateArray())
                    {
                        if (it.ValueKind == System.Text.Json.JsonValueKind.String) blacklist.Add(it.GetString() ?? "");
                    }
                }
                LeafTraderLoad.Logger?.Info("[Leaf] 寄卖供货配置载入: enabled=" + enabled + ", 回购价×" + mult.ToString("0.##")
                    + ", 回供库存×" + stockMult.ToString("0.##") + ", 寄卖位上限 " + maxEntries + ", 自定义黑名单 " + blacklist.Count + " 项");
            }
            else
            {
                LeafTraderLoad.Logger?.Info("[Leaf] supply_config.json 缺失，寄卖供货使用默认配置");
            }
        }
        catch (Exception ex)
        {
            LeafTraderLoad.Logger?.Warning("[Leaf] supply_config.json 解析失败，使用默认配置: " + ex.Message);
        }
        LeafSupplyAccess.SupplyEnabled = enabled;
        LeafSupplyAccess.SupplyBuybackMultiplier = mult;
        LeafSupplyAccess.SupplyStockMultiplier = stockMult;
        LeafSupplyAccess.SupplyMaxEntries = maxEntries;
        LeafSupplyAccess.SupplyBlacklistTpls = blacklist;
    }
}
