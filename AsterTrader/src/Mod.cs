using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Callbacks;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Helpers.Quest;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Helpers.Traders;
using SPTarkov.Server.Core.Generators.Loot;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Enums.Hideout;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables.Globals;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services.InRaid;
using SPTarkov.Server.Core.Services.Commerce;
using SPTarkov.Server.Core.Models.Eft.Match;
using SPTarkov.Server.Core.Services.Modding.Custom;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Cloners;
using SPTarkov.Server.Core.Utils.Json;
using HarmonyLib;
using IoPath = System.IO.Path;

namespace AsterTrader;

[Injectable(InjectionType.Singleton, 100000)]
public class AsterTraderLoad : IOnLoad
{
    internal static class TraderAccess
    {
        internal static TradersTable? Traders;
        internal static string Quest5Id = "";
        internal static ProfileHelper? ProfileHelper;
        internal static QuestHelper? QuestHelper;
        internal static SaveServer? SaveServer;
        internal static InsuranceConfig? InsuranceConfig;
        internal static ICloner? Cloner;
        internal static ISptLogger<AsterTraderLoad>? Logger;
        internal static MailSendService? MailSender;
        // 2026-12-27：任务事件响应缓存（章节笔记增量 NewQuestNotes 走这里，见 MarkStoryNote）
        internal static EventOutputHolder? EventOutputHolder;
        // Aster 访问邀请消息文本（tasks_config.json traderTexts.visitInviteMessage 可改）
        internal static string VisitInviteMessage = AsterVisitInviteText;
        // 模板表引用（结局列表动态过滤用）
        internal static SPTarkov.Server.Core.Models.Spt.Tables.TemplateTable TemplateTable;
        // v4.10.0：q13.5 藏身处满级相关字段已移除，不再改动玩家藏身处
        // v2.44：商店限购系统——不再使用“库存量”，所有商品统一为“每次补货周期限购 N 个”，
        // 基础限购数可在 items_config.json 的 shopLimits 段修改（未配置的商品默认 1）
        internal static string AsterTraderId = "";
        // v4.9.8：开发者测试开关（base.json unlock_all_quests=true）——把全部 Aster 任务置为可接，便于在开发者存档里逐条测试
        internal static bool UnlockAllQuests;
        internal static Dictionary<string, System.Text.Json.JsonElement>? ShopLimitsRaw;
        // ===== 12.24：对话占位符（{玩家名} / {信物短名} / {信物全名}）与信物捕获 =====
        internal static LocaleTable? LocaleTable;
        internal static readonly List<(TraderDialogElement Element, string Lang, string SId, string Template)> DialogPlaceholderTemplates = new();
        internal static Action<PmcData, string>? TokenCapture;
        internal static string TokenShortName = "信物";
        internal static string TokenFullName = "信物";

        internal static void ApplyDialogPlaceholders(PmcData? pmc)
        {
            if (pmc == null || DialogPlaceholderTemplates.Count == 0) return;
            try
            {
                string nick = pmc.Info?.Nickname ?? "";
                if (string.IsNullOrEmpty(nick)) nick = "你";
                string shortName = TokenShortName;
                string fullName = TokenFullName;
                string? sn2 = ReadExtString(pmc, "AsterTokenShort");
                string? fn2 = ReadExtString(pmc, "AsterTokenFull");
                if (!string.IsNullOrEmpty(sn2)) shortName = sn2!;
                if (!string.IsNullOrEmpty(fn2)) fullName = fn2!;
                // 兼容已记录过 tpl 但短名仍是回退值「信物」的档案：重新按 tpl 解析一次
                string? tpl = ReadExtString(pmc, "AsterTokenTpl");
                if (!string.IsNullOrEmpty(tpl) && (string.IsNullOrEmpty(sn2) || sn2 == "信物"))
                {
                    if (TryGetLocaleItemNames(tpl!, out string? rsn, out string? rfn))
                    {
                        shortName = rsn!;
                        fullName = string.IsNullOrEmpty(rfn) ? rsn! : rfn!;
                        TokenShortName = shortName;
                        TokenFullName = fullName;
                        pmc.ExtensionData ??= new Dictionary<string, object>();
                        pmc.ExtensionData["AsterTokenShort"] = shortName;
                        pmc.ExtensionData["AsterTokenFull"] = fullName;
                    }
                }
                string? tokenTpl = ReadExtString(pmc, "AsterTokenTpl");
                foreach (var t in DialogPlaceholderTemplates)
                {
                    if (t.Element.LocalizationDictionary == null || !t.Element.LocalizationDictionary.TryGetValue(t.Lang, out var dict)) continue;
                    string useShort = shortName, useFull = fullName;
                    if (!string.IsNullOrEmpty(tokenTpl) && TryGetLocaleItemNames(tokenTpl!, out string? ls, out string? lf, t.Lang))
                    {
                        useShort = ls!;
                        useFull = string.IsNullOrEmpty(lf) ? ls! : lf!;
                    }
                    dict[new MongoId(t.SId)] = t.Template.Replace("{玩家名}", nick).Replace("{信物短名}", useShort).Replace("{信物全名}", useFull);
                }
            }
            catch (Exception ex)
            {
                Logger?.Warning("[Aster] ApplyDialogPlaceholders 异常: " + ex.Message);
            }
        }

        // 全局本地化表里物品键为 "<tpl> ShortName" / "<tpl> Name"（空格，不是下划线）
        internal static bool TryGetLocaleItemNames(string tpl, out string? shortName, out string? fullName, string lang = "ch")
        {
            shortName = null;
            fullName = null;
            if (string.IsNullOrEmpty(tpl)) return false;
            try
            {
                var gl = LocaleTable?.Global;
                if (gl != null)
                {
                    foreach (string l in (lang == "ch" ? new[] { "ch" } : new[] { lang, "ch" }))
                    {
                        if (!gl.TryGetValue(l, out var lazy) || lazy?.Value == null) continue;
                        var dict = lazy.Value;
                        if (dict.TryGetValue(tpl + " ShortName", out string? sn) && !string.IsNullOrWhiteSpace(sn)) shortName = sn;
                        else if (dict.TryGetValue(tpl + "_ShortName", out sn) && !string.IsNullOrWhiteSpace(sn)) shortName = sn;
                        if (dict.TryGetValue(tpl + " Name", out string? fn) && !string.IsNullOrWhiteSpace(fn)) fullName = fn;
                        else if (dict.TryGetValue(tpl + "_Name", out fn) && !string.IsNullOrWhiteSpace(fn)) fullName = fn;
                        if (!string.IsNullOrEmpty(shortName)) break;
                    }
                }
            }
            catch { }
            return !string.IsNullOrEmpty(shortName);
        }

        private static string? ReadExtString(PmcData pmc, string key)
        {
            if (pmc.ExtensionData == null || !pmc.ExtensionData.TryGetValue(key, out object? o) || o == null) return null;
            if (o is string s) return string.IsNullOrEmpty(s) ? null : s;
            if (o is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                string? v = je.GetString();
                return string.IsNullOrEmpty(v) ? null : v;
            }
            return null;
        }

        internal static void RecordAsterToken(PmcData pmc, string tpl)
        {
            try
            {
                string? shortName = null, fullName = null;
                TryGetLocaleItemNames(tpl, out shortName, out fullName);
                if (string.IsNullOrEmpty(shortName)) shortName = "信物";
                if (string.IsNullOrEmpty(fullName)) fullName = shortName;
                TokenShortName = shortName!;
                TokenFullName = fullName!;
                pmc.ExtensionData ??= new Dictionary<string, object>();
                pmc.ExtensionData["AsterTokenShort"] = shortName!;
                pmc.ExtensionData["AsterTokenFull"] = fullName!;
                pmc.ExtensionData["AsterTokenTpl"] = tpl;
                Logger?.Info("[Aster] 信物已记录: " + fullName + "（短名 " + shortName + "，tpl=" + tpl + "）");
            }
            catch (Exception ex)
            {
                Logger?.Warning("[Aster] RecordAsterToken 异常: " + ex.Message);
            }
        }


        // v2.44：读取单个商品的基础限购——先按货架条目 id 查 items_config.json 的 shopLimits，
        // 再按物品 tpl 查，都没有则默认 1。值可以是数字，也可以是 {"limit":50,"fixed":true}（fixed=不吃好感倍率）。
        internal static double GetShopBaseLimit(string assortId, string tpl, out bool fixedLimit)
        {
            fixedLimit = false;
            double limit = 1.0;
            if (ShopLimitsRaw == null)
            {
                return limit;
            }
            foreach (string key in new[] { assortId, tpl })
            {
                if (!ShopLimitsRaw.TryGetValue(key, out System.Text.Json.JsonElement el))
                {
                    continue;
                }
                if (el.ValueKind == System.Text.Json.JsonValueKind.Number)
                {
                    limit = el.GetDouble();
                    return limit;
                }
                if (el.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (el.TryGetProperty("limit", out System.Text.Json.JsonElement l) && l.ValueKind == System.Text.Json.JsonValueKind.Number)
                    {
                        limit = l.GetDouble();
                    }
                    if (el.TryGetProperty("fixed", out System.Text.Json.JsonElement fx) && fx.ValueKind == System.Text.Json.JsonValueKind.True)
                    {
                        fixedLimit = true;
                    }
                    return limit;
                }
            }
            return limit;
        }

        // v4.9.10 恢复：好感限购倍率阶梯与 base.json loyaltyLevels 的阈值对齐——
        // 1级(0~3.6) 1x / 2级(3.6~9.8) 2x / 3级(9.8~999) 3x / 4级(>=999) 4x，商店显示几级就乘几。
        // 可在 items_trader.json 的 loyaltyMultipliers.levels 覆盖（minStanding 升序，取最高满足的一条）。
        internal static List<(double MinStanding, double Mult)> LoyaltyLevels = new()
        {
            (0.0, 1.0),
            (3.6, 2.0),
            (9.8, 3.0),
            (999.0, 4.0),
        };

        internal static double MultFromStanding(double standing)
        {
            double mult = 1.0;
            foreach ((double minStanding, double m) in LoyaltyLevels)
            {
                if (standing >= minStanding) mult = m;
            }
            return mult;
        }

        // v4.9.10：按“正在浏览货架的档案”自己的 standing 取倍率（多档案互不影响）
        private static bool TryGetSessionStanding(MongoId sessionId, MongoId traderId, out double standing)
        {
            standing = 0.0;
            try
            {
                if (SaveServer == null || sessionId.IsEmpty || !SaveServer.ProfileExists(sessionId)) return false;
                PmcData? pmc = SaveServer.GetProfile(sessionId)?.CharacterData?.PmcData;
                if (pmc?.TradersInfo != null && pmc.TradersInfo.TryGetValue(traderId, out TraderInfo? info) && info?.Standing != null)
                {
                    standing = info.Standing.Value;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static double LastLoggedMult = -1.0;

        // v2.44：把内部货架表的顶层商品重写为基础限购数。
        // 库存量（StackObjectsCount）恒等于限购数、每次访问前重算——商品不再有会耗尽的“存货”，
        // 唯一的限制就是限购次数；显示（GetAssort）与购买校验/扣减（GetTraderAssortsByTraderId）都经由本方法，
        // 两边数值永远一致；SVM 之类的全局商人修改也会被覆盖，对 Aster 无效。
        // GetTraderAssortsByTraderId 只有 traderId 参数拿不到会话，用最近一次 GetAssort 的会话补（单机会话唯一）。
        internal static MongoId LastShopSessionId;

        // ==================== v4.3.0 寄卖供货（卖给 Aster 的物品按市场价回供）====================
        internal static bool SupplyEnabled = true;
        internal static double SupplyBuybackMultiplier = 1.2;
        internal static double SupplyStockMultiplier = 3.0; // v4.7.0：寄卖回供倍数——每卖出 1 件上架可买 N 件
        internal static int SupplyMaxEntries = 100;
        internal static List<string> SupplyBlacklistTpls = new();
        internal static string SupplyDataDir = "";
        internal static HttpResponseUtil? HttpResponder;
        internal static SPTarkov.Server.Core.Utils.JsonUtil? Json;
        internal static readonly HashSet<MongoId> BaseShopTpls = new();   // 货架自售商品（寄卖黑名单）
        internal static readonly HashSet<MongoId> ActiveSupplyItemIds = new(); // 当前已注入货架的供货条目（根+子件）
        internal static readonly Dictionary<MongoId, List<SupplyEntry>> SupplyRegistries = new(); // 档案id → 寄卖单
        internal static readonly System.Collections.Concurrent.ConcurrentDictionary<MongoId, List<StashedSale>> PendingSales = new();

        internal static void ApplyShopLimits(MongoId sessionId)
        {
            try
            {
                if (AsterTraderId == "" || Traders == null)
                {
                    return;
                }
                Trader? trader = Traders.GetTrader(new MongoId(AsterTraderId));
                if (trader?.Assort?.Items == null)
                {
                    return;
                }
                // 好感倍率（v4.9.10）：按“正在看货架的档案”自己的 standing 计算——多档案各算各的；
                // 找不到会话档案时才回退为所有档案最高倍率（旧行为兜底）。
                MongoId asterTraderId = new MongoId(AsterTraderId);
                double mult = 1.0;
                bool sessionStanding = TryGetSessionStanding(sessionId, asterTraderId, out double standing);
                if (sessionStanding)
                {
                    mult = MultFromStanding(standing);
                }
                else if (SaveServer != null)
                {
                    foreach (KeyValuePair<MongoId, SptProfile> kv in SaveServer.GetProfiles())
                    {
                        PmcData? pmc = kv.Value?.CharacterData?.PmcData;
                        if (pmc?.TradersInfo != null && pmc.TradersInfo.TryGetValue(asterTraderId, out TraderInfo? info) && info?.Standing != null)
                        {
                            mult = Math.Max(mult, MultFromStanding(info.Standing.Value));
                        }
                    }
                }
                if (Math.Abs(mult - LastLoggedMult) > 0.01)
                {
                    Logger?.Info("[Aster] Shop purchase limits set to x" + mult.ToString("0.#") + (sessionStanding ? " (standing " + standing.ToString("0.#") + ")" : " (all-profile max)"));
                    LastLoggedMult = mult;
                }
                foreach (Item item in trader.Assort.Items)
                {
                    // 只处理顶层商品（parentId=hideout）；套装子件（枪上挂的弹匣等）不属于"库存"，保持原样
                    if (item.ParentId != "hideout")
                    {
                        continue;
                    }
                    double baseLimit = GetShopBaseLimit(item.Id.ToString(), item.Template.ToString(), out bool fixedLimit);
                    double limit = fixedLimit ? baseLimit : Math.Round(baseLimit * mult);
                    item.Upd ??= new Upd();
                    item.Upd.UnlimitedCount = false;
                    item.Upd.StackObjectsCount = limit;
                    item.Upd.BuyRestrictionMax = (int)limit;
                    item.Upd.BuyRestrictionCurrent = 0;
                }
                // v4.3.0：寄卖供货条目同步（回收旧条目 → 按当前档案寄卖单重新注入）
                SyncSupplyAssort(sessionId, trader);
            }
            catch (Exception ex)
            {
                Logger?.Warning("[Aster] ApplyShopLimits failed: " + ex.Message);
            }
        }

        // ==================== 寄卖供货：登记 / 校验 / 注入 ====================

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

        // 寄卖单载入（每档案一份，缓存于内存；落盘 supply_data/<档案id>.json）
        // v4.3.9：持久化用纯字符串 DTO（不走 MongoId 序列化，避免重启后反序列化出垃圾数据）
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
                    }
                    Logger?.Info("[Aster] 供货单载入: " + sessionId + "（" + loaded.Count + " 位）");
                }
            }
            catch (Exception ex)
            {
                Logger?.Warning("[Aster] 供货单载入失败: " + ex.Message);
            }
            // v4.7.3：迁移旧格式寄卖单——旧版会把弹夹/枪里的子弹（cartridges 子件）一并存进条目，
            // 上架后子弹子件没有 upd，买到手只有 1 发、重启往返后又被清空。载入时剔除 cartridges
            // 子件、重排父引用并按新格式重导结构签名；重导后相同签名的条目（同一弹夹卖过多次、
            // 旧版按带弹/空弹分成多条）合并为一条。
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
                Logger?.Info("[Aster] 供货单迁移: 已剔除弹夹内子弹子件并重排（" + loaded.Count + " 位）");
            }
            SupplyRegistries[sessionId] = loaded;
            return loaded;
        }

        // v4.7.3：旧条目清理——剔除 cartridges 子件、按剩余子件重排父引用、按 BuildSignature 新格式
        // 重导结构签名。新版代码写入的条目重导结果与原签名一致（无操作）；返回是否有改动。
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
                    remap[i + 1] = kept.Count + 1; // 旧 1 基序号 → 新 1 基序号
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
                Logger?.Warning("[Aster] 供货单保存失败: " + ex.Message);
            }
        }

        // 卖出捕获（SellItem 前缀）：校验黑名单并暂存完整物品树；违规时拒绝整笔交易
        internal static bool TryCaptureSale(PmcData profile, SPTarkov.Server.Core.Models.Eft.Trade.ProcessSellTradeRequestData sellRequest, MongoId sessionId, SPTarkov.Server.Core.Models.Eft.ItemEvent.ItemEventRouterResponse output)
        {
            if (!IsSupplyEnabled() || sellRequest.TransactionId != new MongoId(AsterTraderId))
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
                List<Item> tree = SPTarkov.Server.Core.Extensions.ItemExtensions.GetItemWithChildren(items, root.Id)?.ToList() ?? new List<Item> { root };
                string? err = ValidateConsign(root, tree, registry);
                if (err != null)
                {
                    Logger?.Warning("[Aster] 寄卖拒绝: " + err + " (tpl " + root.Template + ")");
                    HttpResponder!.AppendErrorToOutput(output, "[Aster] " + err);
                    return false; // 拒绝整笔交易，物品保留在背包
                }
                stashed.Add(new StashedSale { Root = root, Tree = tree, Count = si.Count ?? 1 });
            }
            PendingSales[sessionId] = stashed;
            return true;
        }

        // 卖出完成（SellItem 后缀）：出售成功 → 登记供货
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
                            // v4.7.3：弹夹里的子弹（cartridges 槽位）一律剔除——寄卖只上干净的空弹夹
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
                Logger?.Info("[Aster] 寄卖登记: " + tpl + " +" + s.Count.ToString("0") + "（合计 " + entry.Count.ToString("0") + "）");
            }
            if (changed)
            {
                SaveRegistry(sessionId, registry);
            }
        }

        // v4.3.5：vanilla 客户端已自带全部出售限制（货币不可卖、任务物品不可卖、带物容器不可卖），
        // 服务端不做任何额外校验，只拦截"Aster 货架自售商品回卖给自己"这一种情况
        private static string? ValidateConsign(Item root, List<Item> tree, List<SupplyEntry> registry)
        {
            string tpl = (string)root.Template;
            if (BaseShopTpls.Contains(new MongoId(tpl)))
            {
                return "这件东西 Aster 的货架上已经有了。";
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

        // 结构签名：同配置的物品（无子件按 tpl；枪械按 树形结构+tpl）归并为同一供货位累加数量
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
                    // v4.7.3：弹夹子弹不计入结构签名——无论卖时装没装弹，都归并为同一个空弹夹供货位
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

        // 供货条目 id：档案id+结构签名 哈希（65b 段，与既有 65a 池隔离；内容不变则 id 稳定）
        private static MongoId NewSupplyEntryId(MongoId sessionId, string signature)
        {
            using (System.Security.Cryptography.SHA1 sha = System.Security.Cryptography.SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes((string)sessionId + "|" + signature));
                string hex = Convert.ToHexString(hash)[..6].ToLowerInvariant();
                return new MongoId("65b000000000000000" + hex);
            }
        }

        // 货架供货同步（每次 ApplyShopLimits 时调用）：回收旧条目 → 按当前档案寄卖单重新注入
        internal static void SyncSupplyAssort(MongoId sessionId, Trader trader)
        {
            foreach (MongoId id in ActiveSupplyItemIds)
            {
                trader.Assort.Items.RemoveAll(x => x.Id == id);
                trader.Assort.BarterScheme.Remove(id);
                trader.Assort.LoyalLevelItems.Remove(id);
            }
            ActiveSupplyItemIds.Clear();
            if (!IsSupplyEnabled() || trader.Assort?.Items == null)
            {
                return;
            }
            List<SupplyEntry> registry = GetRegistry(sessionId);
            // v4.9.12：同一货架内 item id 必须全局唯一，否则客户端 Assortment 反序列化直接失败
            // （ArgumentException: An item with the same key has already been added）。
            var usedIds = new HashSet<MongoId>(trader.Assort.Items.Select(x => x.Id));
            foreach (SupplyEntry entry in registry)
            {
                if (entry.Count <= 0 || !TemplateTable.Items.TryGetValue(new MongoId(entry.RootTpl), out TemplateItem? ti))
                {
                    continue;
                }
                // v4.7.0：回供库存 = 累计卖出数 × stockMultiplier（卖一件可买 N 件）；堆叠/非堆叠统一按此库存上架
                int stocked = (int)Math.Max(1, Math.Round(entry.Count * SupplyStockMultiplier));
                // v4.3.12：JSON 往返创建 Item（与 UTAE 一致），保证内部字段正确初始化
                var rootUpd = new Dictionary<string, object>
                {
                    ["UnlimitedCount"] = false,
                    ["StackObjectsCount"] = (double)stocked,
                    ["BuyRestrictionMax"] = (double)Math.Clamp(stocked, 1.0, int.MaxValue),
                    ["BuyRestrictionCurrent"] = 0.0
                };
                // v4.9.12：只有真正可维修（耐久 > 0）的物品才写入 Repairable；
                // 零耐久头盔/面罩/挂具没有 Repairable 组件，写入会被客户端报
                // "Component Repairable has probably been removed from ..."。
                if (ti.Properties?.MaxDurability is double maxDur && maxDur > 0)
                {
                    rootUpd["Repairable"] = new Dictionary<string, object> { ["MaxDurability"] = maxDur, ["Durability"] = maxDur };
                }
                // v4.9.12：只有带开火模式数组的武器才写入 FireMode；
                // 头盔/护甲/面罩/挂具没有 FireMode 字段，写入会被客户端报
                // "No such field or property FireMode in Headwear/FaceCover/ArmorPlate/Mount"。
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
                    // v4.7.3：兜底——即使寄卖单仍残留子弹子件也绝不上架（子弹无 upd 会变成 1 发/重启丢失）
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
                // v4.9.12：冲突兜底——跳过该条目，绝不让一个坏 id 拖垮整张货架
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
                    Logger?.Warning("[Aster] 供货条目 id 冲突，已跳过: " + (string)entry.EntryId + " (tpl " + entry.RootTpl + ")");
                    continue;
                }
                double basePrice = 0;
                if (TemplateTable.Handbook?.Items != null)
                {
                    HandbookItem? rh = TemplateTable.Handbook.Items.FirstOrDefault(x => x.Id == root.Template);
                    if (rh?.Price is double rp) basePrice += rp;
                    foreach (SupplyPart part in entry.Parts)
                    {
                        // v4.7.3：子弹子件不计入回购价（上架时已剔除）
                        if (string.Equals(part.SlotId, "cartridges", StringComparison.Ordinal)) continue;
                        HandbookItem? ph = TemplateTable.Handbook.Items.FirstOrDefault(x => x.Id == new MongoId(part.Tpl));
                        if (ph?.Price is double pp) basePrice += pp;
                    }
                }
                double price = Math.Max(1.0, Math.Ceiling(basePrice * SupplyBuybackMultiplier));
                trader.Assort.Items.AddRange(items);
                trader.Assort.BarterScheme[entry.EntryId] = new List<List<BarterScheme>>
                {
                    new List<BarterScheme>
                    {
                        new BarterScheme { Count = price, Template = new MongoId("5449016a4bdc2d6f028b456f") }
                    }
                };
                trader.Assort.LoyalLevelItems[entry.EntryId] = 1;
                foreach (Item it in items)
                {
                    ActiveSupplyItemIds.Add(it.Id);
                }
            }
            // v4.4.0：供货条目排在货架最前面
            if (ActiveSupplyItemIds.Count > 0)
            {
                var supplyFirst = trader.Assort.Items.Where(x => ActiveSupplyItemIds.Contains(x.Id)).ToList();
                var rest = trader.Assort.Items.Where(x => !ActiveSupplyItemIds.Contains(x.Id)).ToList();
                trader.Assort.Items.Clear();
                trader.Assort.Items.AddRange(supplyFirst);
                trader.Assort.Items.AddRange(rest);
            }
        }

        private static string GenerateSupplyChildId(MongoId entryId, int index)
        {
            // v4.9.12：子件 id 必须由【完整条目 id + 序号】哈希生成。
            // 旧实现只取 entryId 前 20 位再拼 4 位序号：由于条目 id 前缀固定为
            // "65b000000000000000"，两个哈希前 2 位相同的条目会产生完全相同的子件 id，
            // 客户端 Assortment.FlatItemsToTree 因此抛
            // "An item with the same key has already been added"，整张货架加载失败。
            using (System.Security.Cryptography.SHA1 sha = System.Security.Cryptography.SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes((string)entryId + "|child|" + index));
                return "65b" + Convert.ToHexString(hash)[..21].ToLowerInvariant();
            }
        }

        internal static bool IsSupplyEnabled()
        {
            return SupplyEnabled && HttpResponder != null && Json != null && SupplyDataDir != "";
        }

        // v4.3.1：右键删除寄卖条目（/aster-supply/remove 路由调用）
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
            // 注意：不从 ActiveSupplyItemIds 移除——留给下次 SyncSupplyAssort 统一从货架回收
            Logger?.Info("[Aster] 寄卖删除: " + entry.RootTpl + "（剩余 " + registry.Count + " 位）");
            return "{\"ok\":true}";
        }

        // v4.5.1：列出当前档案全部寄卖条目（下架面板数据源；手拼 JSON，字段都是 hex/数字无需转义）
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

        // 按当前玩家 profile 判断 q5（约定）是否已完成；仅 q5 完成后才开放保险/维修
        internal static bool IsQuest5Done(MongoId sessionId)
        {
            try
            {
                PmcData? pmc = ProfileHelper?.GetPmcProfile(sessionId);
                if (pmc?.Quests == null)
                {
                    return false;
                }

                foreach (QuestStatus q in pmc.Quests)
                {
                    if ((string)q.QId == Quest5Id)
                    {
                        return q.Status == QuestStatusEnum.Success;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger?.Error("[AsterGate] IsQuest5Done exception: " + ex.GetBaseException().Message);
            }

            return false;
        }
    }

    // v4.3.0：寄卖供货 —— 拦截"卖给 Aster"的交易：前缀校验黑名单并暂存完整物品树（违规拒绝整笔出售），
    // 后缀在出售成功后登记供货位（同结构物品累加数量）。补货语义与货架限购一致：每个补货周期可回购 = 已卖出数量。
    public class AsterSellCapturePatch : AbstractPatch
    {
        public AsterSellCapturePatch() : base("aster.supply.sellcapture")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return AccessTools.Method(typeof(SPTarkov.Server.Core.Helpers.Commerce.TradeHelper), "SellItem");
        }

        [PatchPrefix]
        private static bool Prefix(PmcData profileWithItemsToSell, SPTarkov.Server.Core.Models.Eft.Trade.ProcessSellTradeRequestData sellRequest, MongoId sessionId, SPTarkov.Server.Core.Models.Eft.ItemEvent.ItemEventRouterResponse output)
        {
            try
            {
                return TraderAccess.TryCaptureSale(profileWithItemsToSell, sellRequest, sessionId, output);
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Error("[Aster] 寄卖捕获失败: " + ex.Message);
                return true;
            }
        }

        [PatchPostfix]
        private static void Postfix(MongoId sessionId)
        {
            try
            {
                TraderAccess.FinalizeSaleCapture(sessionId);
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Error("[Aster] 寄卖登记失败: " + ex.Message);
            }
        }
    }
    // v4.9.7：Aster 保险整包掷骰（全有或全无）——每个保险包只掷一次骰：
    //   命中（好感 1 级 = base.json return_chance_percent，2 级 / 3 级及以上默认 80 / 100）
    //   → 整包物品+挂件全部回保、一件不丢；未命中 → 整包一件都不回。
    //   （v4.9.6 的"逐件概率"语义作废——用户要求整包语义。）
    //   实现：拦截 InsuranceController.FindItemsToDelete（每个包恰好调用一次、是物品与挂件
    //   所有掷骰的唯一总入口）——命中时 __result 置空集合（什么都不删 → 全部寄回）；
    //   未命中时 __result 置整包全部 item id（整包清空 → 邮件走原版"全灭"路径）。
    //   好感度来自 AsterInsuranceSessionPatch 记录的当前结算档案；任何异常/读不到好感
    //   一律兜底整包全回保（不销毁玩家物品）。
    //   Labs / Labyrinth 全灭豁免仍由下面两个补丁负责（任何地图都能收齐）。
    public static class AsterInsuranceRoll
    {
        public static MongoId CurrentSession;
        public static bool CurrentSessionSet;
        public static int Level1Chance = 50;
        public static int Level2Chance = 80;
        public static int Level3Chance = 100;

        public static bool TryResolveChance(out int level, out int chance)
        {
            level = 0;
            chance = Level1Chance;
            try
            {
                if (!CurrentSessionSet)
                {
                    return false;
                }

                PmcData? pmc = TraderAccess.ProfileHelper?.GetPmcProfile(CurrentSession);
                if (pmc?.TradersInfo == null
                    || !pmc.TradersInfo.TryGetValue(new MongoId(TraderId), out TraderInfo? info)
                    || info == null)
                {
                    return false;
                }

                level = info.LoyaltyLevel ?? 1;
                chance = level <= 1 ? Level1Chance : (level == 2 ? Level2Chance : Level3Chance);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    // v4.9.7：每次结算开始（InsuranceController.ProcessReturnByProfile）记录当前档案，
    //   供整包掷骰读取该档案的 Aster 好感度（结算为同步链，静态记录即当前档案）。
    public class AsterInsuranceSessionPatch : AbstractPatch
    {
        public AsterInsuranceSessionPatch() : base("aster.insurance.session")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return AccessTools.Method(typeof(InsuranceController), "ProcessReturnByProfile");
        }

        [PatchPrefix]
        private static void Prefix(MongoId __0)
        {
            AsterInsuranceRoll.CurrentSession = __0;
            AsterInsuranceRoll.CurrentSessionSet = true;
        }
    }

    // v4.9.7：Aster 保险整包掷骰——命中整包全回保，未命中整包不回；异常兜底整包全回保。
    public class AsterInsuranceAllOrNothingPatch : AbstractPatch
    {
        public AsterInsuranceAllOrNothingPatch() : base("aster.insurance.allornothing")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return AccessTools.Method(
                typeof(InsuranceController),
                "FindItemsToDelete",
                new[] { typeof(string), typeof(SPTarkov.Server.Core.Models.Eft.Profile.Insurance) });
        }

        [PatchPrefix]
        private static bool Prefix(SPTarkov.Server.Core.Models.Eft.Profile.Insurance __1, ref HashSet<MongoId> __result)
        {
            __result = new HashSet<MongoId>();
            try
            {
                if (__1?.TraderId.ToString() != TraderId)
                {
                    return true; // 非 Aster 的保险包走原版
                }

                int count = __1.Items?.Count ?? 0;
                if (!AsterInsuranceRoll.TryResolveChance(out int level, out int chance))
                {
                    TraderAccess.Logger?.Warning("[Aster] 保险整包掷骰：读不到 Aster 好感，兜底整包 " + count + " 件全回保。");
                    return false;
                }

                int roll = Random.Shared.Next(0, 100);
                if (roll < chance)
                {
                    TraderAccess.Logger?.Info("[Aster] 保险整包掷骰：好感 " + level + " 级（" + chance + "%）掷出 " + roll + " → 整包 " + count + " 件全部回保");
                    return false; // __result 已是空集合：什么都不删 → 整包寄回
                }

                if (__1.Items != null)
                {
                    foreach (Item it in __1.Items)
                    {
                        if (it != null)
                        {
                            __result.Add(it.Id);
                        }
                    }
                }

                TraderAccess.Logger?.Info("[Aster] 保险整包掷骰：好感 " + level + " 级（" + chance + "%）掷出 " + roll + " → 整包 " + count + " 件全部不回保");
                return false;
            }
            catch (Exception ex)
            {
                __result = new HashSet<MongoId>(); // 异常兜底：整包全回保，不销毁玩家物品
                TraderAccess.Logger?.Warning("[Aster] 保险整包掷骰异常，兜底整包全回保: " + ex.Message);
                return false;
            }
        }
    }

    public class AsterInsuranceLabsPatch : AbstractPatch
    {
        public AsterInsuranceLabsPatch() : base("aster.insurance.labs")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return AccessTools.Method(typeof(InsuranceController), "IsMapLabsAndInsuranceDisabled");
        }

        [PatchPrefix]
        private static bool Prefix(SPTarkov.Server.Core.Models.Eft.Profile.Insurance __0, ref bool __result)
        {
            try
            {
                if (__0?.TraderId.ToString() == TraderId)
                {
                    __result = false; // 不做 Labs 全灭
                    return false;
                }
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Warning("[Aster] 保险 Labs 补丁异常: " + ex.Message);
            }

            return true;
        }
    }

    public class AsterInsuranceLabyrinthPatch : AbstractPatch
    {
        public AsterInsuranceLabyrinthPatch() : base("aster.insurance.labyrinth")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return AccessTools.Method(typeof(InsuranceController), "IsMapLabyrinthAndInsuranceDisabled");
        }

        [PatchPrefix]
        private static bool Prefix(SPTarkov.Server.Core.Models.Eft.Profile.Insurance __0, ref bool __result)
        {
            try
            {
                if (__0?.TraderId.ToString() == TraderId)
                {
                    __result = false; // 不做 Labyrinth 全灭
                    return false;
                }
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Warning("[Aster] 保险 Labyrinth 补丁异常: " + ex.Message);
            }

            return true;
        }
    }
    // v4.5.0：寄卖条目删除端点。不注册 DynamicRouter（其 HandleDynamicAsync 的 routes.First() 对不匹配
    // URL 抛异常，会把 SPT 整条动态路由链搞崩，见 06 文档 3.9），改为 Harmony 拦截 HttpRouter：
    //   1) CanHandle 后缀：/aster-supply/ 前缀放行（否则监听器直接 404）；
    //   2) GetResponseObjectAsync 前缀：/aster-supply/remove/<entryId> 由本 mod 直接应答，
    //      其余请求原样放行——对 SPT 自身路由零侵入。
    // 客户端带 responsecompressed:0 头 → 监听器走 SendJsonAsync 明文回包，客户端插件无需解帧。
    public class AsterSupplyRoutePatch : AbstractPatch
    {
        public AsterSupplyRoutePatch() : base("aster.supply.route")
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
                if (path != null && path.StartsWith("/aster-supply/", StringComparison.Ordinal))
                {
                    __result = true;
                }
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Warning("[Aster] supply route CanHandle failed: " + ex.Message);
            }
        }
    }

    public class AsterSupplyRemovePatch : AbstractPatch
    {
        private static readonly Regex EntryIdPattern = new Regex("^[0-9a-f]{24}$", RegexOptions.Compiled);

        public AsterSupplyRemovePatch() : base("aster.supply.remove")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return typeof(HttpRouter).GetMethod("GetResponseObjectAsync");
        }

        [PatchPrefix]
        private static bool Prefix(Microsoft.AspNetCore.Http.HttpRequest req, MongoId sessionID, ref ValueTask<object?> __result)
        {
            try
            {
                string? path = req?.Path.Value;
                if (path == null || !path.StartsWith("/aster-supply/", StringComparison.Ordinal))
                {
                    return true; // 非 aster-supply 请求，走原路由
                }
                if (sessionID == MongoId.Empty())
                {
                    __result = ValueTask.FromResult<object?>("{\"ok\":false,\"error\":\"no session\"}");
                    return false;
                }
                // v4.5.1：GET /aster-supply/list → 当前档案的全部寄卖条目（id/tpl/数量），供客户端下架面板展示
                if (path.Equals("/aster-supply/list", StringComparison.Ordinal))
                {
                    __result = ValueTask.FromResult<object?>(TraderAccess.ListSupplyEntries(sessionID));
                    return false;
                }
                if (!path.StartsWith("/aster-supply/remove/", StringComparison.Ordinal))
                {
                    TraderAccess.Logger?.Warning("[Aster] /aster-supply 未知端点: " + path);
                    __result = ValueTask.FromResult<object?>("{\"ok\":false,\"error\":\"unknown endpoint\"}");
                    return false;
                }
                string entryId = path.Substring("/aster-supply/remove/".Length).Trim().ToLowerInvariant();
                if (!EntryIdPattern.IsMatch(entryId))
                {
                    __result = ValueTask.FromResult<object?>("{\"ok\":false,\"error\":\"bad entryId\"}");
                    return false;
                }
                string resp = TraderAccess.RemoveSupplyEntry(sessionID, entryId);
                __result = ValueTask.FromResult<object?>(resp);
                return false;
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Error("[Aster] /aster-supply 处理失败: " + ex.Message);
                __result = ValueTask.FromResult<object?>("{\"ok\":false,\"error\":\"server error\"}");
                return false;
            }
        }
    }

    // 必须 patch GetAllTraders（traderSettings / 对话的数据源，每玩家每请求都会执行）。
    // 直接 patch 小方法 GetTrader 会在 MonoMod 上抛 "SourceClone is not null" 断言、补丁静默失效。
    // 主线章节剧情笔记同步：
    // story1/story2 为 instantComplete，服务端状态机自动推进、客户端不经历 ApplyReward->AddStatusNote，
    // 剧情笔记不会自动写入存档。这里在 quest/list（QuestController.GetClientQuests）返回后，
    // 按当前节点状态把对应 MainQuestNote 写入 pmc.QuestNotes；客户端 QuestNotesData.ctor 会据此重建并显示。
    // 只能 patch Controller 层 GetClientQuests——Helper 层同名方法在 MonoMod 上抛 SourceClone 断言。
    // v2.42：库存一致性机制——以下两个补丁都在访问货架前调用 ApplyStockMultiplier()，
    // 把内部货架表重算为“快照 × 好感倍率”，保证客户端显示（1）与购买校验/扣减（2）读写同一份数据：
    //   1) GetAssort：客户端打开货架时的展示数据
    //   2) GetTraderAssortsByTraderId：购买校验/扣减、跳蚤生成等内部路径
    // 显示多少就能买多少，不会再出现“显示 300 却提示只剩 49”；SVM 的全体商人库存修改同样被覆盖。
    public class AsterStockDisplayPatch : AbstractPatch
    {
        public AsterStockDisplayPatch() : base("aster.stock.display")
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
                if (TraderAccess.AsterTraderId != "" && traderId == new MongoId(TraderAccess.AsterTraderId))
                {
                    TraderAccess.LastShopSessionId = sessionId;
                    TraderAccess.ApplyShopLimits(sessionId);
                }
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Warning("[Aster] AsterStockDisplayPatch failed: " + ex.Message);
            }
        }
    }

    public class AsterStockTradePatch : AbstractPatch
    {
        public AsterStockTradePatch() : base("aster.stock.trade")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return typeof(SPTarkov.Server.Core.Helpers.Traders.TraderHelper).GetMethod("GetTraderAssortsByTraderId", new[]
            {
                typeof(MongoId)
            });
        }

        [PatchPostfix]
        private static void Postfix(MongoId traderId)
        {
            try
            {
                if (TraderAccess.AsterTraderId != "" && traderId == new MongoId(TraderAccess.AsterTraderId))
                {
                    TraderAccess.ApplyShopLimits(TraderAccess.LastShopSessionId);
                }
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Warning("[Aster] AsterStockTradePatch failed: " + ex.Message);
            }
        }
    }

    // ==================== v2.59：Aster 任务物品死亡保留 ====================
    // 需求：清单（items_quest.json）内的任务物品进入任务物品栏后不随死亡掉落。
    // 任务物品栏不在装备树里，客户端死亡搬尸体会绕开它、战后清单仍包含这些物品；
    // 但本服 lostondeath.json questItems=true 会把它们清掉——本补丁对清单内 tpl 强制保留。
    // 注意：只对客户端战后清单里仍存在的物品生效（任务物品栏/特殊槽等都满足）；
    // 被搬进尸体的普通背包内容物不在此列（那是 Unlootable 机制的事）。
    public class AsterQuestItemKeepPatch : AbstractPatch
    {
        public AsterQuestItemKeepPatch() : base("aster.questitem.keep")
        {
        }

        public static readonly HashSet<MongoId> QuestItemTpls = new();

        protected override MethodBase? GetTargetMethod()
        {
            return AccessTools.Method(typeof(SPTarkov.Server.Core.Helpers.InRaid.InRaidHelper), "IsItemKeptAfterDeath");
        }

        [PatchPostfix]
        private static void Postfix(Item itemToCheck, ref bool __result)
        {
            try
            {
                if (!__result && itemToCheck != null && QuestItemTpls.Contains(itemToCheck.Template))
                {
                    __result = true;
                    TraderAccess.Logger?.Info("[Aster] 任务物品死亡保留：" + itemToCheck.Template);
                }
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Error("[Aster] 任务物品保留补丁失败: " + ex.Message);
            }
        }
    }

    public class SyncStoryNotesPatch : AbstractPatch
    {
        public SyncStoryNotesPatch() : base("aster.story.notes")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return typeof(QuestController).GetMethod("GetClientQuests", new[]
            {
                typeof(MongoId)
            });
        }

        [PatchPostfix]
        private static void Postfix(MongoId sessionId)
        {
            // v3.6.0：原挂点 QuestController.GetClientQuests 是一行透传方法，SPT 运行时更新后（.NET 10 JIT）
            // 会被内联进 QuestCallbacks.ListQuests 的调用点，Harmony detour 对内联拷贝无效，收敛从此静默失效
            // （补丁仍显示 ACTIVE、无异常，但所有幂等写入都不发生——章节/任务收敛全部失灵的直接原因）。
            // 收敛主体改由 SyncStoryNotesCallbackPatch 在 QuestCallbacks.ListQuests 前缀执行（路由外层处理器，
            // 经 HttpRouter 委托调用，不会被内联）；本 postfix 保留作冗余，收敛全幂等，双执行无害。
            ConvergeQuestState(sessionId);
        }

        internal static void ConvergeQuestState(MongoId sessionId)
        {
            PmcData? pmc = TraderAccess.ProfileHelper?.GetPmcProfile(sessionId);
            if (pmc?.Quests == null)
            {
                return;
            }
            ConvergeQuestState(pmc);
        }

        // v3.6.1：事件时收敛核心。客户端任务面板话中只吃 items/moving 事件响应里的增量（delta），
        // 不会重拉 quest/list——q20 交付事件里原版失败连锁（q21 失败）能即时显示，
        // 而共享主线变量写入此前不在事件窗口内，玩家永远看不到。
        // 因此收敛还要挂在 QuestHelper.UpdateQuestState 后缀（所有任务状态变更的枢纽，
        // CompleteQuest/FailQuest 都先走它、delta 计算都在其后），让失败/解锁进入同一次事件的增量。
        internal static void ConvergeQuestState(PmcData pmc)
        {
            if (pmc.Quests == null)
            {
                return;
            }
            try
            {
                // v4.9.8：开发者解锁（base.json unlock_all_quests=true）——先于章节收敛且不受 q1 门槛限制，
                // 把全部 Aster 任务（含档案中缺席=Locked 的）幂等置为可接，供开发者存档逐条测试；默认关闭，不影响正常游玩。
                if (TraderAccess.UnlockAllQuests)
                {
                    int unlocked = UnlockLockedAsterQuests(pmc);
                    if (unlocked > 0)
                    {
                        TraderAccess.Logger?.Info("[Aster] 开发者解锁：已将 " + unlocked + " 个 Aster 任务置为可接（unlock_all_quests）");
                    }
                }

                // 章节在 1 号任务（q1 初始）完成后由隐藏 starter 启动。非 guide 章节（自定义章节不是服务端
                // 硬编码的 _guideChapterId）必须由 starter 成功（BuildChapterStarters/StarterCompleted）来启动；
                // instantComplete 仅在客户端生效、隐藏 starter 没有客户端接取动作，服务端状态机只会把它置
                // Started、永不 Success。因此在每客户端必走的 quest/list 入口幂等收敛章节状态。
                if (StatusOf(pmc, Quest1Id) < QuestStatusEnum.Success)
                {
                    return;
                }

                // starter Success（StarterCompleted 判定依据）；章节容器保持 Started
                EnsureStatus(pmc, QuestStarterId, QuestStatusEnum.Success);
                EnsureStatus(pmc, QuestChapterId, QuestStatusEnum.Started);

                // 2026-12-31：q18 大海完成 → 自动解锁猎人 Jaeger（幂等；老档补解锁，新完成由 q18 奖励即时生效）
                if (StatusOf(pmc, Quest18Id) >= QuestStatusEnum.Success)
                {
                    EnsureTraderUnlocked(pmc, JaegerTraderId);
                }

                // 阶段1（初识）：章节启动即 Started；完成 2.5 号任务（q25）后 Success
                QuestStatusEnum q25 = StatusOf(pmc, Quest25Id);
                EnsureStatus(pmc, QuestStory1Id, q25 >= QuestStatusEnum.Success ? QuestStatusEnum.Success : QuestStatusEnum.Started);

                // 章节内 AFS 链 + 外部 GlobalVariableValue 门：避免外部任务条件进入 AFS 导致 HasOpenTask 误判章节已完成
                pmc.Variables ??= new Dictionary<MongoId, int>();
                if (StatusOf(pmc, Quest5Id) >= QuestStatusEnum.Success)
                {
                    pmc.Variables[new MongoId(Story2GateVar)] = 1;
                }
                if (StatusOf(pmc, Quest9Id) >= QuestStatusEnum.Success)
                {
                    pmc.Variables[new MongoId(Story3GateVar)] = 1;
                }
                if (StatusOf(pmc, Quest35Id) >= QuestStatusEnum.Success)
                {
                    pmc.Variables[new MongoId(Story13GateVar)] = 1;
                }

                // 阶段2（誓约）：q5 Success 后 Started，q8 Success 后 Success（q8 完成时 q5 必已完成）
                QuestStatusEnum q8 = StatusOf(pmc, Quest8Id);
                if (q8 >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory2Id, QuestStatusEnum.Success);
                }
                else if (StatusOf(pmc, QuestStory1Id) >= QuestStatusEnum.Success
                    && StatusOf(pmc, Quest5Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory2Id, QuestStatusEnum.Started);
                }

                // 阶段3（真实身份）：阶段2 完成且 q9 Success 后 Started；找到研究文件后由客户端原生 instantComplete 置 Success
                if (StatusOf(pmc, QuestStory2Id) >= QuestStatusEnum.Success
                    && StatusOf(pmc, Quest9Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory3Id, QuestStatusEnum.Started);
                }
                // 阶段4（照片）：阶段3 Success 后 Started；找到邪教徒笔记后由客户端原生置 Success
                if (StatusOf(pmc, QuestStory3Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory4Id, QuestStatusEnum.Started);
                }
                // 阶段5（真相）：阶段4 Success 后 Started；q18 大海完成后翻篇
                if (StatusOf(pmc, QuestStory4Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory5Id, QuestStatusEnum.Started);
                }
                if (StatusOf(pmc, Quest18Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory5Id, QuestStatusEnum.Success);
                    // 阶段6（拯救她）：q18 后开启
                    EnsureStatus(pmc, QuestStory9Id, QuestStatusEnum.Started);
                }
                if (StatusOf(pmc, Quest19Id) >= QuestStatusEnum.Success)
                {
                    // q19 完成（好结局）：阶段6 翻篇，阶段7（等待醒来）开启并保持连载
                    EnsureStatus(pmc, QuestStory9Id, QuestStatusEnum.Success);
                    EnsureStatus(pmc, QuestStory10Id, QuestStatusEnum.Started);
                }

                // q28（阶段7对话）Success：story10 翻篇，阶段8「迷宫的答案」story12 开启
                // （story12 找到实验员笔记后由原生拾取 InstantComplete 置 Success，第一章容器随之 Success）

                if (StatusOf(pmc, Quest28Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory10Id, QuestStatusEnum.Success);
                    EnsureStatus(pmc, QuestStory12Id, QuestStatusEnum.Started);
                    pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
                    MarkStoryNote(pmc, Story12StartedNoteId);
                    // v4.9.18：q28 完成后的「来访问我」主动消息已移除（玩家反馈无用）
                }

                // story12 完成（迷宫找到实验员笔记）：写章节完成笔记，第一章「忘川归人」整体完成
                if (StatusOf(pmc, QuestStory12Id) >= QuestStatusEnum.Success)
                {
                    pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
                    MarkStoryNote(pmc, Story12SuccessNoteId);
                    // 文档：找到实验员的笔记即完成整个章节并展示完成笔记（服务端收敛，不依赖客户端 instantComplete）
                    EnsureStatus(pmc, QuestChapterId, QuestStatusEnum.Success);
                }

                QuestStatusEnum s1 = StatusOf(pmc, QuestStory1Id);
                QuestStatusEnum s2 = StatusOf(pmc, QuestStory2Id);
                QuestStatusEnum s3 = StatusOf(pmc, QuestStory3Id);
                QuestStatusEnum s4 = StatusOf(pmc, QuestStory4Id);
                QuestStatusEnum s5 = StatusOf(pmc, QuestStory5Id);
                QuestStatusEnum s9 = StatusOf(pmc, QuestStory9Id);
                QuestStatusEnum s10 = StatusOf(pmc, QuestStory10Id);

                // 按阶段写 Started 剧情笔记（只写 Started，不写完成笔记）；value=true 直接在章节详情页显示
                pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
                if (s1 >= QuestStatusEnum.Started)
                {
                    MarkStoryNote(pmc, MainQuestNoteId);
                }
                if (s2 >= QuestStatusEnum.Started)
                {
                    MarkStoryNote(pmc, Story2StartedNoteId);
                }
                if (s3 >= QuestStatusEnum.Started)
                {
                    MarkStoryNote(pmc, Story3StartedNoteId);
                }
                if (s4 >= QuestStatusEnum.Started)
                {
                    MarkStoryNote(pmc, Story4StartedNoteId);
                }
                if (s5 >= QuestStatusEnum.Started)
                {
                    MarkStoryNote(pmc, Story5StartedNoteId);
                }
                if (s9 >= QuestStatusEnum.Started)
                {
                    MarkStoryNote(pmc, Story9StartedNoteId);
                }
                if (s10 >= QuestStatusEnum.Started)
                {
                    MarkStoryNote(pmc, Story10StartedNoteId);
                }

                // ===== 章节二「第一及最后一位继承者」：q14 启动；q14.5 推进阶段1→2；q17 推进阶段2→3 =====
                if (StatusOf(pmc, Quest14Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStarter2Id, QuestStatusEnum.Success);
                    EnsureStatus(pmc, QuestChapter2Id, QuestStatusEnum.Started);
                    EnsureStatus(pmc, QuestStory6Id, QuestStatusEnum.Started);
                    MarkStoryNote(pmc, Story6StartedNoteId);
                }
                // q14.5 完成：阶段1（可靠的线索）翻篇，阶段2（中断的线索）开启
                if (StatusOf(pmc, Quest145Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory6Id, QuestStatusEnum.Success);
                    EnsureStatus(pmc, QuestStory7Id, QuestStatusEnum.Started);
                    MarkStoryNote(pmc, Story7StartedNoteId);
                }
                // 章节二阶段2（中断的线索）：在森林锯木厂找到老旧字条后由客户端原生 instantComplete 置 Success；
                // 随后阶段3（森林的线索）开启并保持连载。
                if (StatusOf(pmc, QuestStory7Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory8Id, QuestStatusEnum.Started);
                    MarkStoryNote(pmc, Story8StartedNoteId);
                }

                // q28 Success：story8 翻篇，阶段4「跟随Aster」story11 开启并保持连载
                if (StatusOf(pmc, Quest28Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory8Id, QuestStatusEnum.Success);
                    EnsureStatus(pmc, QuestStory11Id, QuestStatusEnum.Started);
                    pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
                    MarkStoryNote(pmc, Story11StartedNoteId);
                }

                // ===== v2.35：尾声线（q33-q38）与第二章阶段5-7 =====
                // 接取 q35：阶段4「跟随Aster」翻篇（文档：接取 q35 之后完成）
                if (StatusOf(pmc, Quest35Id) >= QuestStatusEnum.Started)
                {
                    EnsureStatus(pmc, QuestStory11Id, QuestStatusEnum.Success);
                }
                // q35 完成：阶段5「和Aster谈谈」开启（上一阶段完成 + q35 完成门）
                if (StatusOf(pmc, Quest35Id) >= QuestStatusEnum.Success
                    && StatusOf(pmc, QuestStory11Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory13Id, QuestStatusEnum.Started);
                    pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
                    MarkStoryNote(pmc, Story13StartedNoteId);
                }
                // q36 完成：阶段5 翻篇
                if (StatusOf(pmc, Quest36Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory13Id, QuestStatusEnum.Success);
                }
                // 阶段6「解救伊琳娜」：上一阶段（story13）完成后开启（不再用 q37 接取做 AFS 门控）
                if (StatusOf(pmc, QuestStory13Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory14Id, QuestStatusEnum.Started);
                    pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
                    MarkStoryNote(pmc, Story14StartedNoteId);
                }
                // q37 完成：阶段6 翻篇
                if (StatusOf(pmc, Quest37Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory14Id, QuestStatusEnum.Success);
                }
                // 阶段7（新增，story16「和Aster谈谈」）：完成上一阶段（story14 解救伊琳娜）后开启（无章节笔记）
                if (StatusOf(pmc, QuestStory14Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory16Id, QuestStatusEnum.Started);
                }
                bool anyEndingBranchDone = StatusOf(pmc, Quest38Id) >= QuestStatusEnum.Success
                    || StatusOf(pmc, Quest250Id) >= QuestStatusEnum.Success
                    || StatusOf(pmc, Quest251Id) >= QuestStatusEnum.Success
                    || StatusOf(pmc, Quest252Id) >= QuestStatusEnum.Success
                    || StatusOf(pmc, Quest253Id) >= QuestStatusEnum.Success;
                // 任一五选一分支完成（q38 / q250~q253）：阶段7「和Aster谈谈」完成
                if (anyEndingBranchDone)
                {
                    EnsureStatus(pmc, QuestStory16Id, QuestStatusEnum.Success);
                }
                // 阶段7 完成：阶段8「踏上逃离塔科夫的旅程」开启（完成 = 从终点站存活撤离）
                if (StatusOf(pmc, QuestStory16Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestStory15Id, QuestStatusEnum.Started);
                    pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
                    MarkStoryNote(pmc, Story15StartedNoteId);
                }
                // story15 完成（终点站逃离）：第二章整体完成
                if (StatusOf(pmc, QuestStory15Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, QuestChapter2Id, QuestStatusEnum.Success);
                    pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
                    MarkStoryNote(pmc, Story15SuccessNoteId);
                }

                // ===== v2.40：q39 完成 → 门票链任务在客户端实时变为「可以接取」（A1 方案）=====
                // 服务器加载时已给 ForHumanity(67bdf8c0) 与「门票」章节容器(68da33fe) 注入
                // AFS 条件 Quest(q39 Success)，客户端原生条件连接器实时评估；玩家从面板接取后
                // 即为 Started，读卡器门禁随之放行（Aster 生物卡由 AsterMasterKey 对齐刷卡）。
                if (StatusOf(pmc, Quest39Id) >= QuestStatusEnum.Success)
                {
                    EnsureStatus(pmc, VanillaEndingTicketChapterId, QuestStatusEnum.Started);
                }


                // q6.5 全境封锁：接取后解锁全部撤离地图（幂等）。原版机制：档案 UnlockedLocations 是客户端
                // 选图锁定的正式判定数据（RewardHelper.UnlockLocation 同款），实时同步、无需重启客户端；
                // base.LockedByQuest 字段的改写只影响客户端重启后的兜底（Q65UnlockMapsPatch），两者叠加。
                if (StatusOf(pmc, Quest65Id) >= QuestStatusEnum.Started)
                {
                    EnsureQ65LocationsUnlocked(pmc);
                }

                // q25 药物 Success 后，主动把 q26 置为可接（SPT 5.0 mailSettings 未实现，quest/list 幂等兜底）
                if (StatusOf(pmc, Quest25MedId) >= QuestStatusEnum.Success
                    && StatusOf(pmc, Quest26Id) < QuestStatusEnum.AvailableForStart)
                {
                    EnsureStatus(pmc, Quest26Id, QuestStatusEnum.AvailableForStart);
                }

                // q13.5 大扫除时间：仅保留任务本身的经验/好感奖励，不再修改藏身处

                // ===== 12.24：结局五选一分支（q38 / q250~q253）→ q39 + 后续对话任务（q263 / q262 / q260）=====
                {
                    pmc.Variables ??= new Dictionary<MongoId, int>();
                    int LV(string id) { return pmc.Variables.TryGetValue(new MongoId(id), out int v) ? v : 0; }
                    void SV(string id, int v) { pmc.Variables[new MongoId(id)] = v; }
                    bool Q37Ok = StatusOf(pmc, Quest37Id) >= QuestStatusEnum.Success;
                    bool Q249Ok = StatusOf(pmc, LeafQuest249Id) >= QuestStatusEnum.Success;
                    int leafOath = LV(LeafOathVar);
                    int leafPath = LV(LeafFinalPathVar);
                    int leafLegacy = LV(LeafLegacySerumVar);
                    bool necklaceHeld = pmc.Inventory?.Items != null && pmc.Inventory.Items.Any(it => it != null && (string)it.Template == AsterNecklaceTpl);
                    SV(NecklaceHeldVar, necklaceHeld ? 1 : 0);
                    // 12.27：结局门控与 q38 的互斥锁。入口条件（q38 可接时门控必假）只挡一时；
                    // 玩家接取 q38 后再回头推进 Leaf（q246/q248/q249）仍能让下面四个门控翻真，同档开出第二条结局线。
                    // 故 q38 一旦接取（>= Started），四个门控永久关闭，Gate 变量也会随之为 0。
                    bool Q38NotStarted = StatusOf(pmc, Quest38Id) < QuestStatusEnum.Started;
                    bool g253 = Q38NotStarted && Q37Ok && leafPath == 1;
                    bool g250 = Q38NotStarted && Q37Ok && Q249Ok && leafOath == 1 && leafLegacy == 1;
                    bool g251 = Q38NotStarted && Q37Ok && Q249Ok && leafOath == 1 && leafLegacy != 1;
                    bool g252 = Q38NotStarted && Q37Ok && Q249Ok && leafOath == 2;
                    SV(Gate253Var, g253 ? 1 : 0);
                    SV(Gate250Var, g250 ? 1 : 0);
                    SV(Gate251Var, g251 ? 1 : 0);
                    SV(Gate252Var, g252 ? 1 : 0);
                    if (g253) EnsureStatus(pmc, Quest253Id, QuestStatusEnum.AvailableForStart);
                    if (g250) EnsureStatus(pmc, Quest250Id, QuestStatusEnum.AvailableForStart);
                    if (g251) EnsureStatus(pmc, Quest251Id, QuestStatusEnum.AvailableForStart);
                    if (g252) EnsureStatus(pmc, Quest252Id, QuestStatusEnum.AvailableForStart);
                    bool doneAny = StatusOf(pmc, Quest38Id) >= QuestStatusEnum.Success
                        || StatusOf(pmc, Quest250Id) >= QuestStatusEnum.Success
                        || StatusOf(pmc, Quest251Id) >= QuestStatusEnum.Success
                        || StatusOf(pmc, Quest252Id) >= QuestStatusEnum.Success
                        || StatusOf(pmc, Quest253Id) >= QuestStatusEnum.Success;
                    SV(UnifiedBranchDoneVar, doneAny ? 1 : 0);
                    bool terminalDone = StatusOf(pmc, QuestStory15Id) >= QuestStatusEnum.Success;
                    bool g263 = terminalDone && StatusOf(pmc, Quest253Id) >= QuestStatusEnum.Success;
                    bool g262 = terminalDone && (StatusOf(pmc, Quest251Id) >= QuestStatusEnum.Success || StatusOf(pmc, Quest252Id) >= QuestStatusEnum.Success);
                    bool g260 = terminalDone && StatusOf(pmc, Quest250Id) >= QuestStatusEnum.Success;
                    SV(Gate263Var, g263 ? 1 : 0);
                    SV(Gate262Var, g262 ? 1 : 0);
                    SV(Gate260Var, g260 ? 1 : 0);
                    if (g263) EnsureStatus(pmc, Quest263Id, QuestStatusEnum.AvailableForStart);
                    if (g262) EnsureStatus(pmc, Quest262Id, QuestStatusEnum.AvailableForStart);
                    if (g260) EnsureStatus(pmc, Quest260Id, QuestStatusEnum.AvailableForStart);
                    // 修正旧逻辑提前解锁：未通关终点站前，把仅处于“可接取”的收尾结局任务移出档案，
                    // 避免 q250/q251/q252/q253 完成后立刻出现 q260/q262/q263；通关后由上方重新置为可接取。
                    if (!terminalDone)
                    {
                        RemoveAvailableQuestStatus(pmc, Quest263Id);
                        RemoveAvailableQuestStatus(pmc, Quest262Id);
                        RemoveAvailableQuestStatus(pmc, Quest260Id);
                    }
                    TraderAccess.ApplyDialogPlaceholders(pmc);
                }

                // 12.27：q40 春日完成即把「继承者」直接写入服务端档案，
                // 不再依赖战局结束时客户端上报（否则藏身处完成对话后未结束战局就转生/重启会丢失）
                if (StatusOf(pmc, Quest40Id) >= QuestStatusEnum.Success)
                {
                    EnsureAchievementInProfile(pmc, InheritorAchievementId, "继承者");
                }
                }
            catch (Exception ex)
            {
                // 章节/笔记同步失败不得影响任务列表
                TraderAccess.Logger?.Error("[AsterStory] sync failed: " + ex.GetBaseException().Message);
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

        // 2026-12-27：点亮章节笔记并走原版通知通道（同原版 QuestRewardHelper.AddQuestNote）——
        // 新点亮的 noteId 追加进 EventOutputHolder 当前响应缓存的 NewQuestNotes，客户端才会当场刷新章节详情页；
        // 否则只写服务端存档，客户端本地 QuestNotes 不更新，要等整份 profile 重下发（登录/战后）才显示。
        internal static void MarkStoryNote(PmcData pmc, string noteId)
        {
            pmc.QuestNotes ??= new Dictionary<MongoId, bool>();
            MongoId id = new MongoId(noteId);
            bool alreadyLit = pmc.QuestNotes.TryGetValue(id, out bool old) && old;
            pmc.QuestNotes[id] = true;
            if (!alreadyLit) NotifyNewQuestNote(pmc, id);
        }

        // item-event 处理期间（QuestHelper.UpdateQuestState 后缀）→ 随当次响应下发；
        // 其它时机（QuestCallbacks.ListQuests 前缀）→ 留在缓存 output 里，随下一次 item-event 响应下发
        // （EventOutputHolder 只在 ItemEventCallbacks.HandleEvents 的 finally 里 ResetOutput）。
        private static void NotifyNewQuestNote(PmcData pmc, MongoId noteId)
        {
            try
            {
                if (TraderAccess.EventOutputHolder == null || pmc.SessionId == null) return;
                MongoId sessionId = pmc.SessionId.Value;
                if (sessionId.IsEmpty) return;
                SPTarkov.Server.Core.Models.Eft.ItemEvent.ItemEventRouterResponse? output =
                    TraderAccess.EventOutputHolder.GetOutput(sessionId);
                if (output?.ProfileChanges == null) return;
                if (!output.ProfileChanges.TryGetValue(sessionId, out var change) || change == null) return;
                change.NewQuestNotes ??= new List<MongoId>();
                if (!change.NewQuestNotes.Contains(noteId)) change.NewQuestNotes.Add(noteId);
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Warning("[Aster] NotifyNewQuestNote error: " + ex.Message);
            }
        }

        // 仅移除“可接取但尚未接取”的任务状态；Started/Success 等已推进状态不动，避免破坏存档。
        private static void RemoveAvailableQuestStatus(PmcData pmc, string id)
        {
            if (pmc.Quests == null) return;
            for (int i = pmc.Quests.Count - 1; i >= 0; i--)
            {
                QuestStatus q = pmc.Quests[i];
                if ((string)q.QId == id && q.Status == QuestStatusEnum.AvailableForStart)
                {
                    pmc.Quests.RemoveAt(i);
                }
            }
        }

        // v4.8.0：Aster 原生可访问——在 profile 返回前幂等确保 pmc.TradersInfo[AsterId] 存在且
        // DialogueAvailable=true / Unlocked=true / Disabled=false。
        // 原版机制：客户端"访问"按钮可点性由 TradersInfo[traderId].DialogueAvailable 决定
        // （与 Unlocked 分控：Unlocked 控制商店可进，DialogueAvailable 控制进入对话/Narrate 场景）。
        // Aster 是 mod 动态加入 TraderTable 的，SPT 新建档案流程不认识它，从不写 DialogueAvailable，
        // 导致客户端访问按钮灰、需要 AsterVisit 客户端插件强制点亮——而 ForceButtonInteractable
        // 直接把底层 _defaultUIButton.Interactable 改写为 true，切到下一个商人时不被原版 Init 重置，
        // 造成"强制访问延续到下一个商人"的 bug。这里按原生商人（Prapor/Therapist/Ragman）的初始字段补齐，
        // 让 Aster 从新档案起就像它们一样原生可访问，客户端不再需要任何强制点亮。
        internal static void EnsureAsterTraderInfo(PmcData? pmc)
        {
            if (pmc?.TradersInfo == null) return;
            try
            {
                string idStr = TraderAccess.AsterTraderId;
                if (string.IsNullOrEmpty(idStr)) return;
                MongoId id = new MongoId(idStr);
                if (!pmc.TradersInfo.TryGetValue(id, out TraderInfo? info) || info == null)
                {
                    // 缺条目（新档案/老档案）：按原生初始值补一条
                    pmc.TradersInfo[id] = new TraderInfo
                    {
                        LoyaltyLevel = 1,
                        SalesSum = 0,
                        Standing = 0.2,
                        Unlocked = true,
                        Disabled = false,
                        DialogueAvailable = true,
                    };
                    TraderAccess.Logger?.Info("[Aster] EnsureAsterTraderInfo: 新建 TradersInfo 条目（unlocked+dialogueAvailable=true）");
                }
                else
                {
                    // 已存在：只强制解锁相关字段，不覆盖玩家积累的 standing/salesSum/loyaltyLevel
                    bool changed = false;
                    if (info.Unlocked != true) { info.Unlocked = true; changed = true; }
                    if (info.Disabled != false) { info.Disabled = false; changed = true; }
                    if (info.DialogueAvailable != true) { info.DialogueAvailable = true; changed = true; }
                    if (changed)
                    {
                        TraderAccess.Logger?.Info("[Aster] EnsureAsterTraderInfo: 补 dialogueAvailable=true / unlocked=true（已存在条目）");
                    }
                }
                // 2026-12-31：q18 大海完成 → 自动解锁猎人 Jaeger（幂等；老档/读档时补齐）
                if (StatusOf(pmc, Quest18Id) >= QuestStatusEnum.Success)
                {
                    EnsureTraderUnlocked(pmc, JaegerTraderId);
                }
            }
            catch (Exception e)
            {
                TraderAccess.Logger?.Warning("[Aster] EnsureAsterTraderInfo 异常: " + e.Message);
            }
        }

        // 2026-12-31：幂等解锁任意原版商人（Unlocked 控制商店可进，DialogueAvailable 控制可进入对话），
        // 只提升解锁字段，不覆盖玩家已积累的 standing / salesSum / loyaltyLevel。
        internal static void EnsureTraderUnlocked(PmcData? pmc, string traderIdStr)
        {
            if (pmc?.TradersInfo == null || string.IsNullOrEmpty(traderIdStr)) return;
            try
            {
                MongoId id = new MongoId(traderIdStr);
                if (!pmc.TradersInfo.TryGetValue(id, out TraderInfo? info) || info == null)
                {
                    pmc.TradersInfo[id] = new TraderInfo
                    {
                        LoyaltyLevel = 1,
                        SalesSum = 0,
                        Standing = 0.2,
                        Unlocked = true,
                        Disabled = false,
                        DialogueAvailable = true,
                    };
                    TraderAccess.Logger?.Info("[Aster] EnsureTraderUnlocked: 新建 TradersInfo 条目 " + traderIdStr + "（unlocked+dialogueAvailable=true）");
                }
                else
                {
                    bool changed = false;
                    if (info.Unlocked != true) { info.Unlocked = true; changed = true; }
                    if (info.Disabled != false) { info.Disabled = false; changed = true; }
                    if (info.DialogueAvailable != true) { info.DialogueAvailable = true; changed = true; }
                    if (changed)
                    {
                        TraderAccess.Logger?.Info("[Aster] EnsureTraderUnlocked: 解锁商人 " + traderIdStr + "（unlocked+dialogueAvailable=true）");
                    }
                }
            }
            catch (Exception e)
            {
                TraderAccess.Logger?.Warning("[Aster] EnsureTraderUnlocked 异常: " + e.Message);
            }
        }

        // 幂等把任务推进到目标状态：不存在则新建；只提升不回退。
    private static void EnsureStatus(PmcData pmc, string id, QuestStatusEnum target)
        {
            if (pmc.Quests == null)
            {
                pmc.Quests = new List<QuestStatus>();
            }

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
        }

        // 12.27：服务端主动写成就，防止只存在于客户端本地、未战局上报就转生/重启丢失
        private static void EnsureAchievementInProfile(PmcData pmc, string achievementId, string name)
        {
            try
            {
                pmc.Achievements ??= new Dictionary<MongoId, long>();
                MongoId id = new MongoId(achievementId);
                if (pmc.Achievements.ContainsKey(id))
                {
                    return;
                }
                pmc.Achievements[id] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                TraderAccess.Logger?.Info("[Aster] 成就已写入服务端档案: " + achievementId + " " + name);
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Warning("[Aster] 写入成就异常: " + ex.GetBaseException().Message);
            }
        }

        // v4.9.8：开发者解锁——遍历模板表，把 Aster 商人名下所有仍处于 Locked（含档案中缺席）的任务
        // 幂等提升为 AvailableForStart。只提升锁定位；已接/已完成/失败/未到时间（AvailableAfter）不受影响。
        private static int UnlockLockedAsterQuests(PmcData pmc)
        {
            var quests = TraderAccess.TemplateTable?.Quests;
            string asterTraderId = TraderAccess.AsterTraderId;
            if (quests == null || string.IsNullOrEmpty(asterTraderId))
            {
                return 0;
            }

            int count = 0;
            foreach (var kv in quests)
            {
                Quest? tpl = kv.Value;
                if (tpl == null || (string)tpl.TraderId != asterTraderId)
                {
                    continue;
                }

                string questId = (string)kv.Key;
                if (StatusOf(pmc, questId) == QuestStatusEnum.Locked)
                {
                    EnsureStatus(pmc, questId, QuestStatusEnum.AvailableForStart);
                    count++;
                }
            }
            return count;
        }

        // q6.5「全境封锁」接取后幂等解锁全部撤离地图（原版档案机制，客户端实时生效）
        internal static void EnsureQ65LocationsUnlocked(PmcData pmc)
        {
            pmc.UnlockedLocations ??= new List<string>();
            foreach (string loc in Q65UnlockMapIds)
            {
                if (!pmc.UnlockedLocations.Contains(loc))
                {
                    pmc.UnlockedLocations.Add(loc);
                }
            }
        }

        internal static QuestStatus? FindQuest(PmcData pmc, string id)
        {
            if (pmc.Quests == null)
            {
                return null;
            }
            foreach (QuestStatus q in pmc.Quests)
            {
                if ((string)q.QId == id)
                {
                    return q;
                }
            }
            return null;
        }

    }

    // v3.6.0：任务状态收敛的正式挂点——/client/quest/list 的路由处理器 QuestCallbacks.ListQuests 前缀。
    // 路由处理器由 HttpRouter 经委托调用，JIT 不会内联，Harmony 前缀必然生效；在响应构建前收敛，
    // 本次返回的任务列表即包含收敛后的状态（主线开关变量写入后一次刷新即可见可接）。
    public class SyncStoryNotesCallbackPatch : AbstractPatch
    {
        public SyncStoryNotesCallbackPatch() : base("aster.story.notes.callback")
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
            SyncStoryNotesPatch.ConvergeQuestState(sessionID);
        }
    }

    // 12.24：/client/dialogue 前缀——按当前存档重写含占位符的对话本地化文本（共享模板原地刷新，每次从原始模板重写）
    public class DialogPlaceholderPatch : AbstractPatch
    {
        public DialogPlaceholderPatch() : base("aster.dialog.placeholders")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return typeof(DataCallbacks).GetMethod("GetDialogue", new[]
            {
                typeof(string),
                typeof(EmptyRequestData),
                typeof(MongoId)
            });
        }

        [PatchPrefix]
        private static void Prefix(string url, EmptyRequestData _, MongoId sessionID)
        {
            try
            {
                PmcData? pmc = TraderAccess.ProfileHelper?.GetPmcProfile(sessionID);
                TraderAccess.ApplyDialogPlaceholders(pmc);
            }
            catch (Exception e)
            {
                TraderAccess.Logger?.Warning("[Aster] DialogPlaceholderPatch.Prefix 异常: " + e.Message);
            }
        }
    }

    // 12.24：玩家向 Aster 交付信物（HandoverQuest 前缀）时记录信物模板 id → 短名/全名写入档案 ExtensionData
    public class AsterTokenHandoverPatch : AbstractPatch
    {
        public AsterTokenHandoverPatch() : base("aster.token.handover")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return typeof(QuestController).GetMethod("HandoverQuest", new[]
            {
                typeof(PmcData),
                typeof(SPTarkov.Server.Core.Models.Eft.Quests.HandoverQuestRequestData),
                typeof(MongoId)
            });
        }

        [PatchPrefix]
        private static void Prefix(PmcData pmcData, SPTarkov.Server.Core.Models.Eft.Quests.HandoverQuestRequestData request, MongoId sessionID)
        {
            try
            {
                if (pmcData == null || request == null) return;
                if ((string)request.QuestId != TraderAccess.Quest5Id) return;
                var items = request.Items;
                if (items == null || items.Count == 0) return;
                string itemId = (string)items[0].Id;
                Item? item = pmcData.Inventory?.Items?.FirstOrDefault(x => x != null && (string)x.Id == itemId);
                if (item == null) return;
                TraderAccess.TokenCapture?.Invoke(pmcData, (string)item.Template);
            }
            catch (Exception e)
            {
                TraderAccess.Logger?.Warning("[Aster] AsterTokenHandoverPatch.Prefix 异常: " + e.Message);
            }
        }
    }

    // v4.8.0：每次客户端拉取完整 profile（/client/game/profile/）前幂等补齐 Aster 的 TradersInfo。
    // 挂 GetProfileData 前缀——这是登录后客户端拿到 TradersInfo 的最早接口，保证本次登录 Aster 访问按钮
    // 就是原生可点状态，不再依赖 AsterVisit 客户端强制点亮，也不会把强制状态泄漏到下一个商人。
    public class EnsureAsterTraderInfoPatch : AbstractPatch
    {
        public EnsureAsterTraderInfoPatch() : base("aster.traderinfo.ensure")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return typeof(ProfileCallbacks).GetMethod("GetProfileData", new[]
            {
                typeof(string),
                typeof(EmptyRequestData),
                typeof(MongoId)
            });
        }

        [PatchPrefix]
        private static void Prefix(string url, EmptyRequestData _, MongoId sessionID)
        {
            try
            {
                PmcData? pmc = TraderAccess.ProfileHelper?.GetPmcProfile(sessionID);
                SyncStoryNotesPatch.EnsureAsterTraderInfo(pmc);
            }
            catch (Exception e)
            {
                TraderAccess.Logger?.Warning("[Aster] EnsureAsterTraderInfoPatch.Prefix 异常: " + e.Message);
            }
        }
    }

    // v3.6.1：任务状态变更时收敛——QuestHelper.UpdateQuestState 是 AcceptQuest/CompleteQuest/FailQuest
    // 共用的状态写入枢纽（protected），CompleteQuest 里的原版失败连锁（q21 猎人的忠告随 q20 完成而失败）
    // 和随后的 delta 计算（GetDeltaQuests / GetQuestsWithDifferentStatuses）都在它之后执行。
    // 挂后缀后，主线开关变量与 q21 失败状态随交付事件增量即时到达客户端任务面板。
    public class SyncQuestStateChangePatch : AbstractPatch
    {
        public SyncQuestStateChangePatch() : base("aster.story.statechange")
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
            SyncStoryNotesPatch.ConvergeQuestState(pmcData);
        }
    }

    // v3.7.0：0号任务「自未来归塑万物」完成 → Aster 商店全部解锁。
    // 原版货架任务锁由 AssortHelper.StripLockedQuestAssort 在每次 GetAssort 时按全局 QuestAssort 映射
    // + 档案任务状态剔除（无档案级解锁列表，QuestAssort 一条目只能绑一个任务）。本补丁在该方法前缀
    // 判断：Aster 商人 + 档案 q0 已 Success → 跳过剔除，完整货架（含全部任务锁商品）对该档案可见可买；
    // 其余商人、未完成 q0 的档案一律照常剔除，不污染全局数据。
    public class AsterQuest0ShopUnlockPatch : AbstractPatch
    {
        public AsterQuest0ShopUnlockPatch() : base("aster.shop.q0unlock")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return typeof(SPTarkov.Server.Core.Helpers.Traders.AssortHelper).GetMethod("StripLockedQuestAssort", new[]
            {
                typeof(PmcData),
                typeof(MongoId),
                typeof(TraderAssort),
                typeof(Dictionary<string, Dictionary<MongoId, MongoId>>),
                typeof(bool)
            });
        }

        [PatchPrefix]
        private static bool Prefix(PmcData pmcProfile, MongoId traderId, TraderAssort traderAssorts,
            Dictionary<string, Dictionary<MongoId, MongoId>> mergedQuestAssorts, bool isFlea, ref TraderAssort __result)
        {
            try
            {
                if (traderId == new MongoId(TraderId)
                    && SyncStoryNotesPatch.StatusOf(pmcProfile, Quest0Id) >= QuestStatusEnum.Success)
                {
                    // 跳过原版剔除：0号任务完成后 Aster 商店全部解锁。
                    // 必须把输入原样赋给 __result 再返回 false——否则原方法被跳过、返回 null，货架会整体清空。
                    __result = traderAssorts;
                    return false;
                }
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Warning("[Aster] q0 shop unlock check failed: " + ex.Message);
            }
            return true;
        }
    }

    // 把 Aster 专属物品加入随机战利品池黑名单（空投 / 随机容器 / 合作撤离奖励都不会刷出）
    public class ExcludeAsterLootPatch : AbstractPatch
    {
        private static readonly HashSet<MongoId> AsterExclusiveTpls = new HashSet<MongoId>
        {
            new MongoId(AsterIbuprofenTpl),
            new MongoId(AsterBloodTpl),
            new MongoId(BalletPosterTpl),
            new MongoId(AsterNecklaceTpl),
            new MongoId(AsterCombatStimTpl),
            new MongoId(AsterRestoreStimTpl),
            new MongoId(AsterResearchFileTpl),
            new MongoId(AsterCultNoteTpl),
            new MongoId(AsterArmorPlateTpl),
            new MongoId(AsterOldLetterTpl),
            new MongoId(Aster50CalTpl),
            new MongoId(AsterCultAmuletTpl),
            new MongoId(AsterCultAmulet2Tpl),
            new MongoId(AsterReserveCultAmuletTpl),
            new MongoId(AsterReserveCultAmulet2Tpl),
            new MongoId(AsterRitualAmuletTpl),
            new MongoId(AsterPropranololTpl),
            new MongoId(AsterStreetPropranololTpl),
            new MongoId(MessengerLetterTpl),
            new MongoId(IrinaNecklaceTpl),
            // v4.0.1：补齐后期新增物品——此前不在黑名单内，会被随机战利品池刷出，
            // 而客户端战利品节点树没有自定义模板的节点，战局加载时报
            // "node for item id … is null"（…1af/…4c9 即此因）与图标渲染异常。
            new MongoId(AsterDeagleMag14Tpl),
            new MongoId(AsterDeagleAmmoTpl),
            new MongoId(AsterClueTpl),
            new MongoId(AsterParrotTpl),
            new MongoId(AsterMasterKeyTpl),
            new MongoId(AsterSedativeTpl),
            new MongoId(AsterTrazodoneTpl),
            new MongoId(AsterRejectionSerumTpl),
            new MongoId(AsterResearcherNoteTpl),
            new MongoId(AsterBlankCardTpl),
            new MongoId(AsterSpecialSyringeTpl),
            new MongoId(AsterBiometricKeycardTpl),
            new MongoId(AsterSalineSolutionTpl),
            new MongoId(AsterPureStimTpl),
            new MongoId(AsterPouchTpl),
            new MongoId(AsterToffeeTpl) // 太妃糖：只在普通食物散落点刷，不进空投/奖励池
        };

        public ExcludeAsterLootPatch() : base("aster.loot.exclude")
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
            itemTplBlacklist.UnionWith(AsterExclusiveTpls);
        }
    }


    // q6.5「全境封锁」：任务接取（含已完成）后，解除 q6.5 全部撤离地图的封锁。
    // 客户端选图界面按地图 base 顶层的 IsSecret/Locked/LockedByQuest 判定能否进入（服务端进图不再校验），
    // 所以在 client/locations（LocationController.GenerateAll）响应里把 q6.5 十张图的这三个字段全部置 false。
    // GenerateAll 返回的 LocationBase 是 LocationTable 内的对象引用，直接改会污染全局表（未接任务的档案也会
    // 被解锁），因此命中的地图克隆后替换进响应，未命中的保持原引用不动。
    public class Q65UnlockMapsPatch : AbstractPatch
    {
        public Q65UnlockMapsPatch() : base("aster.q65.unlockmaps")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return typeof(LocationController).GetMethod("GenerateAll", new[]
            {
                typeof(MongoId)
            });
        }

        [PatchPostfix]
        private static void Postfix(MongoId sessionId, LocationsGenerateAllResponse __result)
        {
            try
            {
                PmcData? pmc = TraderAccess.ProfileHelper?.GetPmcProfile(sessionId);
                if (pmc == null || __result?.Locations == null
                    || SyncStoryNotesPatch.StatusOf(pmc, Quest65Id) < QuestStatusEnum.Started)
                {
                    return;
                }

                int unlocked = 0;
                MongoId[] keys = __result.Locations.Keys.ToArray();
                foreach (MongoId key in keys)
                {
                    LocationBase? map = __result.Locations[key];
                    if (map == null || !Q65UnlockMapIds.Contains(map.Id))
                    {
                        continue;
                    }
                    if (!map.IsSecret && !map.Locked && !map.LockedByQuest)
                    {
                        continue;
                    }
                    map = TraderAccess.Cloner?.Clone(map) ?? map;
                    map.IsSecret = false;
                    map.Locked = false;
                    map.LockedByQuest = false;
                    __result.Locations[key] = map;
                    unlocked++;
                }

                if (unlocked > 0)
                {
                    TraderAccess.Logger?.Info("[Aster] q6.5 全境封锁解除：本次响应已解锁 " + unlocked + " 张撤离地图（IsSecret/Locked/LockedByQuest → false）。");
                }
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Error("[Aster] Q65UnlockMapsPatch failed: " + ex.GetBaseException().Message);
            }
        }
    }

    public const string TraderId = "65a0000000000000000000a2";
    public const string RagmanTraderId = "5ac3b934156ae10c4430e83c";
    public const string TherapistTraderId = "54cb57776803fa99248b456e";
    public const string JaegerTraderId = "5c0647fdd443bc2504c2d371";
    public const string IbuprofenTpl = "5af0548586f7743a532b7e99";
    public const string MorphineTpl = "544fb3f34bdc2d03748b456a"; // 吗啡（旧强效镇静剂克隆基底）
    public const string OloloVitaminsTpl = "62a0a043cf4a99369e2624a5"; // OLOLO 复合维生素瓶（普萘洛尔/曲唑酮克隆基底，不可使用）
    public const string DisposableSyringeTpl = "5d1b3f2d86f774253763b735"; // 一次性注射器（强效镇静剂克隆基底）
    public const string PerfotoranTpl = "637b6251104668754b72f8f9";
    public const string AlexGreenPosterTpl = "675a06b84ff23436160d802f";
    public const string ProkillNecklaceTpl = "5c1267ee86f77416ec610f72";
    public const string RubTpl = "5449016a4bdc2d6f028b456f";
    public const string Dorm314KeyTpl = "5780cf7f2459777de4559322";
    public const string QuestAmuletTpl = "6908edf0a99bfa6b670f825f";
    public const string DesertEagleTpl = "669fa39b48fc9f8db6035a0c"; // v3.5.10：沙漠之鹰 L5 → L6（商店/任务奖励全跟随）；配件同步换 L6 枪管/套筒
    public const string DesertEagleBarrel = "669fa47da0bab4e8510d9526"; // v3.5.10：L6 .50AE 152毫米枪管（原 L5 127mm）
    public const string DeagleFrontSight = "668fe5ec4315934ba10c6f96";
    public const string DeagleRearSight = "668fe5e1800f0244f9036e46";
    public const string DesertEagleGrip = "66a0da76b6f47fcfeb025e96";
    public const string DesertEagleReceiver = "669fa4d97a09bc295603b496"; // v3.5.10：L6 手枪套筒（原 L5 AE）
    public const string DesertEagleMag = "668fe5c5f35310705d02b696";
    public const string AsterDeagleMag14Tpl = "65a0000000000000000001af"; // v2.38：沙鹰.50AE 14发弹匣（克隆7发弹匣，弹容14，商店上架）
    public const string MagazineParentId = "5448bc234bdc2d3c308b4569"; // 弹匣父类 Magazine
    public const string AsterDeagleAmmoTpl = "65a0000000000000000001b0"; // v2.39：.50AE Aster特制弹（减后座/降发热，商店替换 FMJ Bull）
    public const string AmmoParentId = "5485a8684bdc2da71d8b4567"; // 子弹父类 Caliber
    public const string Ammo50aeFmjB = "6a60f36fb3d057447a095aee";
    public const string PrimorskySkybridgeKeyTpl = "63a39e1d234195315d4020bd"; // Primorsky 46-48 天桥钥匙（q30 初始）
    // q10 飞来横财：Concordia 64 公寓钥匙 / 办公室钥匙 / Thicc 箱
    public const string Concordia64KeyTpl = "63a71e922b25f7513905ca20";
    public const string Concordia64OfficeKeyTpl = "63a71e86b7f4570d3a293169";
    public const string ThiccItemCaseTpl = "5c0a840b86f7742ffa4f2482";
    public const string ThiccWeaponCaseTpl = "5b6d9ce188a4501afc1b2b25";
    public const string NativeParrotTpl = "62a091170b9d3c46de5b6cf2"; // 原版 Axel 鹦鹉雕像（任务鹦鹉克隆源，1×2 贵重品）
    public const string A2607Tpl = "57e26fc7245977162a14b800";
    public const string AkulaTpl = "674d90b55704568fe60bc8f5";
    // q3 信物奖励：Mazoni 金色哑铃 / 马雕像 / Chainlet 项链 / 卫生纸
    public const string GoldenDumbbellTpl = "6937edb912d456a817083e82";
    public const string HorseFigurineTpl = "573478bc24597738002c6175";
    public const string ChainletTpl = "573474f924597738002c6174";
    public const string ToiletPaperTpl = "5c13cef886f774072e618e82";
    // q6 八种指定情报（按 Aster.txt 顺序）
    private static readonly string[] Quest6InfoTpls = new string[]
    {
        "5c12613b86f7743bbe2c3f76", // Intelligence folder 情报文件夹
        "679b992329acd1f2f60985a5", // Labrys research notes 研发记录
        "6389c8c5dbfd5e4b95197e6b", // TerraGroup "Blue Folders" 蓝文件夹
        "61bf7c024770ee6f9c6b8b53", // Secure magnetic tape cassette 加密磁带盒
        "590c37d286f77443be3d7827", // SAS drive 硬盘
        "62a0a16d0b9d3c46de5b6e97", // Military flash drive 军用闪存
        "590c621186f774138d11ea29", // v3.7.5：加密U盘改为 IronKey（普通情报类战利品；原 660bbc47 同名但实战不刷）
        "590c651286f7741e566b6461"  // Slim diary 袖珍日记
    };
    public const string MedicalParentId = "5448f3a14bdc2d27728b4569";
    public const string MedicalSuppliesParentId = "57864c8c245977548867e7f1"; // MedicalSupplies 医疗杂物节点（维生素/注射器父类）
    public const string StimulatorParentId = "5448f3a64bdc2d60728b456a";
    public const string FlyerParentId = "6759673c76e93d8eb20b2080";
    public const string JewelryParentId = "57864a3d24597754843f8721";
    public const string BarterItemRootId = "5448eb774bdc2d0a728b4567";
    public const string InfoItemRootId = "5448ecbe4bdc2d60728b4568";

    // 地图 ID（SPT quest.json locationIdMap / locations 目录官方值）
    public const string LocStreets = "5714dc692459777137212e12";
    public const string LocInterchange = "5714dbc024597771384a510d";
    public const string LocCustoms = "56f40101d2720b2a4d8b45d6";
    public const string LocFactory = "55f2d3fd4bdc2d5f408b4567";
    public const string LocShoreline = "5704e554d2720bac5b8b456e";
    public const string LocLighthouse = "5704e4dad2720bb55b8b4567";
    public const string LocReserve = "5704e5fad2720bc05b8b4567";
    public const string LocLaboratory = "5b0fc42d86f7744a585f9105";
    public const string LocLabyrinth = "6733700029c367a3d40b02af";
    public const string LocIcebreaker = "69af492a4819ea4ba10a69c5";
    public const string LocWoods = "5704e3c2d2720bac5b8b4567";

    public const string NewIdBase = "65a0000000000000000001";
    public const string RIdBase = "65a0000000000000000002"; // v2.19 q18-q28 条件/奖励独立 ID 前缀（合法 hex，与主池隔离）
    public const string AsterIbuprofenTpl = "65a0000000000000000001a1";
    public const string AsterBloodTpl = "65a0000000000000000001a2";
    public const string BalletPosterTpl = "65a0000000000000000001a3";
    public const string AsterNecklaceTpl = "65a0000000000000000001a4";
    public const string IbuprofenAssortId = "65a0000000000000000001a5";
    public const string BloodAssortId = "65a0000000000000000001a6";
    public const string AsterClueTpl = "65a0000000000000000001a7";
    public const string AsterParrotTpl = "65a0000000000000000001a8"; // q10 任务专属 Axel 鹦鹉（克隆自原版，仅 64 房刷）
    public const string AsterNoteAssortId = "65a0000000000000000001aa"; // 商店售卖实例 id
    public const string VictimNoteTpl = "689b53952b1ac3b0810b7fe0"; // 原版"受害者的笔记"（Notes 父类，note_from_arshavin 纸张模板）
    public const string NotesParentId = "67a27459e3515dec4105927b"; // Notes 可阅读笔记父类
    public const string AsterMasterKeyTpl = "65a0000000000000000001ab"; // 伊琳娜的万能开锁器（克隆 RB-BK 符号钥匙，7 次）
    public const string MasterKeyAssortId = "65a0000000000000000001ac"; // 万能开锁器商店售卖实例 id
    public const string AsterCombatStimTpl = "65a0000000000000000001ad"; // Aster 的战斗针剂（注射器，3 次）
    public const string CombatStimAssortId = "65a0000000000000000001ae"; // 战斗针剂商店售卖实例 id
    public const string Sj6Tpl = "5c0e531d86f7747fa23f4d42"; // SJ6 TGLabs 战斗兴奋剂（战斗针剂克隆基底/材质）
    public const string CultKeyTpl = "5d80c60f86f77440373c4ece"; // 克隆源：RB-BK 符号钥匙（储备站邪教房，MaximumNumberOfUsage=10）
    public const string ETGChangeTpl = "5c0e534186f7747fa1419867"; // 克隆基底：eTG-change 再生兴奋剂注射器（BuffseTGchange）
    public const string AsterRestoreStimTpl = "65a0000000000000000001e0"; // Aster的复原针剂（6 次，耐力/生命各 +400 持续 2 秒）
    public const string RestoreStimAssortId = "65a0000000000000000001e1"; // 复原针剂商店售卖实例 id
    public const string KeyMechanicalParentId = "5c99f98d86f7745c314214b3"; // 机械钥匙父类 KeyMechanical
    public const string Quest1Id = "65a0000000000000000001b1";
    public const string Quest25Id = "65a0000000000000000001b3";
    public const string Quest3Id = "65a0000000000000000001b4";
    public const string Quest4Id = "65a0000000000000000001b5";
    public const string Quest5Id = "65a0000000000000000001b6";
    public const string Quest6Id = "65a0000000000000000001b7";
    public const string Quest65Id = "65a0000000000000000001b9";
    // q6.5「全境封锁」开放解锁的全部地图：任务条件的 11 张撤离图（含 v3.5.1 追加的森林）。
    // 值为各 base.json 顶层 Id；任务接取后由 EnsureQ65LocationsUnlocked 写档案 UnlockedLocations
    // （客户端实时解锁），并由 Q65UnlockMapsPatch 在 client/locations 响应里解除
    // IsSecret/Locked/LockedByQuest 作客户端重启后的兜底。
    public static readonly string[] Q65UnlockMapIds = new string[]
    {
        "TarkovStreets", "Interchange", "bigmap", "factory4_day", "Shoreline",
        "Lighthouse", "RezervBase", "laboratory", "Labyrinth", "Icebreaker", "Woods"
    };
    public const string Quest7Id = "65a0000000000000000001ba";
    public const string Quest8Id = "65a0000000000000000001bb";
    public const string Quest9Id = "65a0000000000000000001c0";
    public const string Quest10Id = "65a0000000000000000001c5"; // q10 飞来横财
    public const string Quest11Id = "65a0000000000000000001c6"; // q11 飞来横祸
    public const string Quest105Id = "65a0000000000000000001c7"; // q10.5 等待
    public const string Quest115Id = "65a0000000000000000001c8"; // q11.5 寻找Aster
    public const string Quest12Id = "65a0000000000000000001c9"; // q12 家
    public const string Quest13Id = "65a0000000000000000001ca"; // q13 两个人
    public const string Quest45Id = "65a0000000000000000001d0"; // q45 借住（对话任务，q11.5 后开放，q12 前置）
    public const string Quest45DoneVar = "65a0000000000000000001d1"; // q45 对话走完 Profile 变量
    // v3.5：三个闲聊任务（纯对话，插在主线之间做剧情过渡；两个选项都 complete）
    public const string Quest55Id = "65a0000000000000000001d4"; // q55 闲聊（q4 后开放，q5 前置）
    public const string Quest55DoneVar = "65a0000000000000000001d5"; // q55 对话走完 Profile 变量
    public const string Quest88Id = "65a0000000000000000001d8"; // q88 闲聊（q5 后开放，q8 前置）
    public const string Quest88DoneVar = "65a0000000000000000001d9"; // q88 对话走完 Profile 变量
    public const string Quest99Id = "65a0000000000000000001dc"; // q99 闲聊（q8 后开放，q9 前置）
    public const string Quest99DoneVar = "65a0000000000000000001dd"; // q99 对话走完 Profile 变量
    public const string Quest131Id = "65a0000000000000000001cb"; // q13.1 战斗针剂
    public const string Quest133Id = "65a0000000000000000001cc"; // q13.3 森林（q13.1 后开放，q14 前置）
    public const string QuestChapterId = "65a0000000000000000001bc";
    public const string QuestStarterId = "65a0000000000000000001bd";
    public const string MainQuestNoteId = "65a0000000000000000001be";   // story1 开始（认识 Aster）笔记
    public const string Story1SuccessNoteId = "65a0000000000000000001c1"; // story1 完成（获得线索）笔记
    public const string QuestStory1Id = "65a0000000000000000001bf";
    public const string QuestStory2Id = "65a0000000000000000001c2"; // story2（真实身份）
    public const string Story2StartedNoteId = "65a0000000000000000001c3";
    public const string Story2SuccessNoteId = "65a0000000000000000001c4";
    public const string Story2GateVar = "65a000000000000000000590"; // 章节一阶段2 外部完成门（q5 Success）
    public const string Story2PrevCondId = "65a000000000000000000591"; // 章节一阶段2 AFS（阶段1 Success）
    // ===== v2.16：章节 5 阶段（找物品推进）+ q14 线索；v2.17：换材质、笔记刷点移储备站、新章节二 =====
    public const string ResearchFileBaseTpl = "689b50ec127673bbd40706d1"; // 原版「更新企业协作流程的文件指示」（研究文件克隆基底，Notes 可阅读）
    public const string SpyNetNoteBaseTpl = "68d3041818d70f97e704ad7b"; // 原版「间谍网络部署情况报告」（邪教徒笔记克隆基底，Notes 可阅读）
    public const string FerroRigBaseTpl = "689479cb47e5acd1e10be986"; // 原版 Ferro Concepts FCPC V5 插板胸挂（黑色军团）（胸挂克隆基底）
    public const string Granit4RSPlateTpl = "656f63c027aed95beb08f62c"; // v3.5.9：原版 Granit 4RS 防弹插板（前部），6 级——q14 任务物品新克隆基底（普通物品类）
    public const string ArmorPlateParentId = "644120aa86ffbe10ee032b6f"; // 防弹插板类 parent
    public const string RigParentId = "5448e5284bdc2dcb718b4567"; // 胸挂父类 ChestRig
    public const string AsterResearchFileTpl = "65a000000000000000000114"; // 泰拉集团的研究文件（章节3，街区邪教房）
    public const string AsterCultNoteTpl = "65a000000000000000000115"; // 邪教徒的笔记（章节4，储备站邪教房）
    public const string AsterArmorPlateTpl = "65a000000000000000000116"; // 被贯穿的 Ferro 胸挂（q14，中心区 fusion 二楼）
    public const string Quest14Id = "65a000000000000000000117"; // q14 线索
    public const string QuestStory3Id = "65a000000000000000000118"; // story3 真实身份（街区邪教房研究文件）
    public const string QuestStory4Id = "65a000000000000000000119"; // story4 照片（储备站邪教徒笔记）
    public const string QuestStory5Id = "65a00000000000000000011a"; // story5 真相（连载，永不完成）
    public const string Story3StartedNoteId = "65a00000000000000000011b";
    public const string Story4StartedNoteId = "65a00000000000000000011c";
    public const string Story5StartedNoteId = "65a00000000000000000011d";
    public const string Story5PlaceholderCondId = "65a00000000000000000011e"; // story5 永不完成的占位条件
    public const string Story3GateVar = "65a000000000000000000592"; // 章节一阶段3 外部完成门（q9 Success）
    public const string Story3PrevCondId = "65a000000000000000000593"; // 章节一阶段3 AFS（阶段2 Success）
    // ===== v2.17：章节二「第一及最后一位继承者」+ 老旧字条 =====
    public const string QuestChapter2Id = "65a00000000000000000011f"; // 章节二容器
    public const string QuestStarter2Id = "65a000000000000000000120"; // 章节二隐藏 starter（q14 完成触发）
    public const string QuestStory6Id = "65a000000000000000000121"; // 章节二阶段1（连载占位）
    public const string Story6StartedNoteId = "65a000000000000000000122"; // 章节二阶段1 Started 笔记
    public const string AsterOldLetterTpl = "65a000000000000000000123"; // 一张整洁的老旧字条（伊琳娜信物，复用 Aster 笔记材质）
    public const string HeirChapterAFFCondId = "65a000000000000000000124"; // 章节二容器 AFF（阶段1 Success）
    public const string HeirStarterAFSCondId = "65a000000000000000000125"; // 章节二 starter AFS（q14 Success）
    public const string HeirStarterAFFCondId = "65a000000000000000000126"; // 章节二 starter AFF（q14 Success）
    public const string HeirStarterFailCondId = "65a000000000000000000127"; // 章节二 starter Fail（章节二 Started）
    public const string HeirStory6AFSCondId = "65a000000000000000000128"; // 章节二阶段1 AFS（starter2 Success）
    public const string HeirStory6PlaceholderCondId = "65a000000000000000000129"; // 章节二阶段1 永不完成占位（v2.18 起废弃，保留常量）
    // ===== v2.18：大搜查 / 仪式 / 化三归一 / 世界之眼 + 章节二阶段2/3（12.27：非致命手段 / 魔法！已删除） =====
    // —— 新物品克隆基底 ——
    public const string Ammo50aeBaseTpl = "668fe62ac62660a5d8071446"; // 原版 .50 AE FMJ（Caliber127x33，1×1）
    public const string StreletsAmuletBaseTpl = "68da4fe6f0e86677fe06bfe4"; // 原版 Strelets 护身符（珠宝，1×1）
    public const string HolyAmuletBaseTpl = "64d0b40fbe2eed70e254e2d4"; // 原版神圣护身符（IsSpecialSlotOnly，特殊装备栏）
    public const string HolyAmuletParentId = "64b69b0c8f3be32ed22682f8"; // 神圣护身符直接父类（特殊物品分支）
    // —— 新物品 tpl ——
    public const string Aster50CalTpl = "65a000000000000000000131"; // .50口径子弹（q14.5，中心区 fusion）
    public const string AsterCultAmuletTpl = "65a000000000000000000132"; // 邪教徒的护身符（q15 街区邪教房1）
    public const string AsterCultAmulet2Tpl = "65a0000000000000000005c2"; // 邪教徒的护身符（q15 街区邪教房2专用独立物品）
    public const string AsterReserveCultAmuletTpl = "65a0000000000000000005c1"; // 邪教徒的护身符（q16 储备站邪教房1）
    public const string AsterReserveCultAmulet2Tpl = "65a0000000000000000005c3"; // 邪教徒的护身符（q16 储备站邪教房2专用独立物品）
    public const string AsterRitualAmuletTpl = "65a000000000000000000133"; // 仪式用护身符（q17 初始给，特殊装备栏）
    // —— 新任务 id ——
    public const string Quest145Id = "65a000000000000000000135"; // q14.5 大搜查（中心区找 .50 子弹）
    public const string Quest15RitualId = "65a000000000000000000136"; // q15 仪式（街区两邪教房找2护身符）
    public const string Quest16Id = "65a000000000000000000137"; // q16 化三归一（储备站两邪教房找2护身符）
    public const string Quest17Id = "65a000000000000000000138"; // q17 世界之眼的指引（街区诊所病房放护身符）
    // —— 章节二阶段2/3 ——
    public const string QuestStory7Id = "65a000000000000000000139"; // 章节二阶段2（q14.5 后开启）
    public const string QuestStory8Id = "65a00000000000000000013a"; // 章节二阶段3（q17 后开启，连载永不完成）
    public const string Story7StartedNoteId = "65a00000000000000000013b";
    public const string Story8StartedNoteId = "65a00000000000000000013c";
    public const string HeirStory6AFFCondId = "65a00000000000000000013d"; // 阶段1 AFF（q14.5 Success）
    public const string HeirStory7AFSCondId = "65a00000000000000000013e"; // 阶段2 AFS（q14.5 Success）
    public const string HeirStory7AFFCondId = "65a00000000000000000013f"; // 阶段2 AFF（q17 Success）
    public const string HeirStory8AFSCondId = "65a000000000000000000140"; // 阶段3 AFS（q17 Success）
    public const string HeirStory8PlaceholderCondId = "65a000000000000000000141"; // 阶段3 永不完成占位
    public const string HeirChapterAFF7CondId = "65a000000000000000000142"; // 章节二容器 AFF（阶段2 Success）
    public const string HeirChapterAFF8CondId = "65a000000000000000000143"; // 章节二容器 AFF（阶段3 Success）
    // ===== v2.19：普萘洛尔 + q18-q28 + 章节一目标6/7（拯救她/等待醒来）=====
    public const string AsterPropranololTpl = "65a000000000000000000144"; // 普萘洛尔特效药（q21 森林锯木厂，布洛芬基底）
    public const string AsterStreetPropranololTpl = "65a0000000000000000005c4"; // 普萘洛尔特效药（q25 街区药店专用独立物品）
    public const string AsterSedativeTpl = "65a000000000000000000145"; // 强效镇静剂（q25 街区药店2，吗啡基底）
    public const string AsterTrazodoneTpl = "65a000000000000000000159"; // 曲唑酮特效药（q25 街区药店3，布洛芬基底）
    // q27 甜品：五种甜食任意凑够 5 份（FiR 上交）；Slickers 士力架当前版本已移除，用一盒牛奶替代
    public static readonly string[] SweetTpls = new[]
    {
        "57505f6224597709a92585a9", // Alyonka 巧克力
        "59e3577886f774176a362503", // 一包糖
        "5734773724597737fd047c14", // 炼乳罐头
        "5bc9b156d4351e00367fbce9", // DevilDog 蛋黄酱
        "575146b724597720a27126d5", // 一盒牛奶
        "544fb6cc4bdc2d34748b456e"  // v4.1.2：士腻架能量棒（用户要求加入甜品池）
    };
    public const string Quest18Id = "65a000000000000000000146"; // q18 大海（任意地区击杀任意1，Aster昏迷）
    public const string Quest19Id = "65a000000000000000000147"; // q19 恶魔（枢纽，完成 q20 或 q21 任一后完成）
    public const string Quest21Id = "65a000000000000000000149"; // q21 猎人的忠告（Jaeger，森林找普萘洛尔）
    public const string Quest24Id = "65a000000000000000000157"; // q24 过去（Jaeger，q21 分支，无目标立即完成）
    public const string Quest25MedId = "65a000000000000000000158"; // q25 药物（Aster，完成q24，三药店拾取；注意与 q2.5 的 Quest25Id 区分）
    public const string Quest26Id = "65a00000000000000000015a"; // q26 苏醒（隐藏对话任务，q25 后由 InLobby 邮件/藏身处进入对话，不在任务面板）
    public const string Quest27Id = "65a00000000000000000015c"; // q27 甜品（q26 好结局后，正常面板，上交五份甜食）
    public const string MedicalBranchDoneVar = "65a00000000000000000015d"; // q20 或 q21 任一完成（q19 AFF 自动完成）
    public const string DrugQuestUnlockVar = "65a00000000000000000015e"; // q24 完成或 q20 完成（q25 药物 AFS）
    public const string Quest26DoneVar = "65a000000000000000000160"; // q26 对话走完（q26 AFF，统一 Success）

    // ===== v3.7.0：0号任务「自未来归塑万物」（开局可接，上交 200w 卢布+500 欧+1000 刀 → Aster 商店全解锁 + 5 盒太妃糖）=====
    // 完成后的解锁与小包恒久生效，不参与任何支线失败/重置逻辑。
    public const string Quest0Id = "65a0000000000000000004c0";        // 0号任务
    public const string Q0LevelCondId = "65a0000000000000000004c1";   // 0号 开局可接（等级≥1）
    public const string Q0RubCondId = "65a0000000000000000004c2";     // 0号 上交 8000000 卢布
    public const string Q0EurCondId = "65a0000000000000000004c3";     // 0号 上交 500 欧元
    public const string Q0UsdCondId = "65a0000000000000000004c4";     // 0号 上交 1000 美元
    public const string Q0PouchRewardId = "65a0000000000000000004c5"; // 0号 奖励：太妃糖（原小包奖励位）
    public const string Q21UnknownStandingId = "65a0000000000000000004c6"; // q21 猎人的忠告 未知奖励：+0.1 Aster 好感
    public const string EuroTpl = "569668774bdc2da2298b4568";         // 欧元（v3.7.1 修正：此前与美元写反）
    public const string UsdTpl = "5696686a4bdc2da3298b456a";          // 美元

    public const string QuestStory9Id = "65a00000000000000000014b"; // 章节一目标6 拯救她（q18后开，q19后完）
    public const string Story9StartedNoteId = "65a00000000000000000014c";
    public const string QuestStory10Id = "65a00000000000000000014d"; // 章节一目标7 等待醒来（q19后开，连载）
    public const string Story10StartedNoteId = "65a00000000000000000014e";
    public const string Chapter1Story9AFFCondId = "65a00000000000000000014f"; // 章节一容器 AFF（目标6 Success）
    public const string Chapter1Story10AFFCondId = "65a000000000000000000150"; // 章节一容器 AFF（目标7 Success，连载不满足）
    public const string Story5Quest18AFFCondId = "65a000000000000000000151"; // Story5 新 AFF（q18 Success）
    public const string Story9AFSCondId = "65a000000000000000000152"; // Story9 AFS（q18 Success）
    public const string Story9AFFCondId = "65a000000000000000000153"; // Story9 AFF（q19 Success）
    public const string Story10AFSCondId = "65a000000000000000000154"; // Story10 AFS（q19 Success）
    public const string Story10PlaceholderCondId = "65a000000000000000000155"; // Story10 永不完成占位（连载）
    public const string WardZoneId = "Zone_silient_hill_ward"; // 街区综合诊所二楼病房（寂静岭烧伤女孩梗，原生 LeaveItemAtLocation）
    public const string LocGroundZero = "653e6760052c01c1c805532f"; // 中心区 Ground Zero（Sandbox）任务地图
    public const string AsterVisitDialogueId = "65a000000000000000000170";
    public const string BuffsAsterBlood = "Buffs_AsterBlood";
    public const string BuffsAsterCombat = "Buffs_AsterCombat";
    public const string BuffsAsterRestore = "Buffs_AsterRestore"; // 复原针剂：耐力回复+400/秒、生命恢复+400/秒，各持续 2 秒

    // ===== v2.20: q7.5 武器 / q28 字条对话 / q29 迷宫笔记 / q30 伊琳娜家；旧 id base ...01/...02 全段占满，启用新 base ...03 =====
    public const string IdBase3 = "65a0000000000000000003";
    // -- 新物品 tpl（0 段）--
    public const string AsterRejectionSerumTpl = "65a000000000000000000300"; // 排异血清（止血剂基底：止血+移骨折+修复坏死+回血150/s，MaxHpResource 1200）
    public const string AsterResearcherNoteTpl = "65a000000000000000000302"; // 实验员的笔记（可阅读，q29 目标）
    public const string AsterBlankCardTpl = "65a000000000000000000303"; // 空白卡片（q30 目标，空白 RFID 基底）
    public const string AsterSpecialSyringeTpl = "65a000000000000000000304"; // 特殊注射器（q30 目标，一次性注射器基底）
    public const string AsterBiometricKeycardTpl = "65a000000000000000000305"; // 生物识别钥匙卡（7 次，开所有钥匙卡锁+四图门票，商店）
    public const string AsterSalineSolutionTpl = "65a000000000000000000306"; // 零号溶剂（q31 目标，盐水瓶 nacl 基底）
    public const string AsterToffeeTpl = "65a0000000000000000005f4"; // 太妃糖（原版白糖基底，普通食物刷点，只能卖给 Leaf）
    public const string ToffeeAssortId = "65a0000000000000000003f9"; // 太妃糖商店报价条目 id（约定 q5 完成后解锁，5 白糖换 1，基础限购 1，随好感倍率增库存）
    // -- 新任务 id（1 段）--
    public const string Quest75Id = "65a000000000000000000310"; // q7.5 武器
    public const string Quest28Id = "65a000000000000000000311"; // q28（隐藏对话）
    public const string Quest29Id = "65a000000000000000000312"; // q29 迷宫（v2.27：完成 q30 后开启，初始物品生物识别卡）
    public const string Quest30Id = "65a000000000000000000313"; // q30 伊琳娜家
    public const string Quest31Id = "65a00000000000000000031e"; // q31 实验室（v2.27 新增：接取 q29 后开启，取回零号溶剂）
    public const string Quest28DoneVar = "65a000000000000000000314"; // q28 对话走完 Profile 变量（q28 AFF）
    // -- assort 售卖实例 id（1 段续）--
    public const string DeagleAssortId = "65a000000000000000000315";
    public const string DeagleMagAssortId = "65a000000000000000000316";
    public const string DeagleAmmoAssortId = "65a000000000000000000317";
    public const string BiometricAssortId = "65a000000000000000000318";
    public const string RejectionSerumAssortId = "65a000000000000000000319";
    // -- v2.21: 章节补齐：第一章阶段8 / 第二章阶段4 --
    public const string QuestStory11Id = "65a00000000000000000031a"; // 第二章阶段4 搁置寻找、跟随Aster（连载，永不完成）
    public const string QuestStory12Id = "65a00000000000000000031b"; // 第一章阶段8 迷宫找到实验员笔记（章节 Success 结束）
    public const string Story11StartedNoteId = "65a00000000000000000031c";
    public const string Story12StartedNoteId = "65a00000000000000000031d";
    public const string Story12SuccessNoteId = "65a00000000000000000031f"; // story12 完成笔记（v2.27：章节完成笔记）

    // v2.28：q28 完成后 Aster 发出的访问邀请消息（原版访问系统同款"消息提醒玩家来对话"）
    public const string AsterVisitInviteText = "···那个·····你现在有空吗？来找我一下吧···有话想当面和你说。";

    // v2.35：尾声线 q33-q38 + 第二章阶段5-7（base4/base5/base6 段全新占用；v2.30 q32 破冰船会面测试产物已删除）
    public const string Quest33Id = "65a000000000000000000410";      // q33 对话任务（q29+q31 完成后，Aster 剧情对话）
    public const string Quest34Id = "65a000000000000000000411";      // q34 信息（Ragman，工厂找信使的信件）
    public const string Quest35Id = "65a000000000000000000412";      // q35 世界的灯塔（Ragman，灯塔海边找伊琳娜的手枪）
    public const string Quest36Id = "65a000000000000000000413";      // q36 离合诗（对话任务，q35 完成后）
    public const string Quest37Id = "65a000000000000000000414";      // q37 破冰船击杀 Wedge
    public const string Quest38Id = "65a000000000000000000415";      // q38 对话任务（q37 完成后，占位文本）
    public const string Quest39Id = "65a000000000000000000433";      // q39 忘川归人，踏雪寻春（q38 完成后，接取即完成，开启门票结局链）
    public const string Quest40Id = "65a000000000000000000434";      // q40 春日（完成 q38 且通关终点站 story15 后解锁，对话任务）
    public const string Quest40DoneVar = "65a000000000000000000435"; // q40 对话走完 Profile 变量
    public const string QuestStory13Id = "65a000000000000000000416"; // 第二章阶段5 和Aster谈谈（阶段4 后开 + q35 门，q36 后完）
    public const string QuestStory14Id = "65a000000000000000000417"; // 第二章阶段6 解救伊琳娜（阶段5 后开，q37 后完）
    public const string Story13GateVar = "65a000000000000000000594"; // 第二章阶段5 外部完成门（q35 Success）
    public const string Story13PrevCondId = "65a000000000000000000595"; // 第二章阶段5 AFS（阶段4 Success）
    public const string QuestStory16Id = "65a00000000000000000041d"; // 第二章阶段7（新增）和Aster谈谈（story14 后开；q38 或任一结局分支完成后完；无章节笔记）
    public const string QuestStory15Id = "65a000000000000000000418"; // 第二章阶段8 踏上逃离（阶段7 后开，终点站撤离完）
    public const string Story13StartedNoteId = "65a000000000000000000419";
    public const string Story14StartedNoteId = "65a00000000000000000041a";
    public const string Story15StartedNoteId = "65a00000000000000000041b";
    public const string Story15SuccessNoteId = "65a00000000000000000041c"; // 章节二完成笔记
    public const string MessengerLetterTpl = "65a000000000000000000421"; // 信使的信件（q34 目标，原生信件克隆）
    public const string IrinaNecklaceTpl = "65a000000000000000000422"; // 伊琳娜的项链（q35 目标，prokill 项链同款，v2.36 文档更新）

    // ===== v3.10.0：q134 闲聊（q13 后）/ q135 神秘墨镜（q133 后，接取即完成，奖励墨镜+商店解锁）=====
    // 两者均为接取即完成的线性支线。
    public const string Quest134Id = "65a0000000000000000004ca";     // q134 闲聊
    public const string Quest134DoneVar = "65a0000000000000000004cc"; // q134 对话走完 Profile 变量
    public const string Q134StartCondId = "65a0000000000000000004ce"; // q134 接取条件（q13 Success）
    public const string Q134FinishCondId = "65a0000000000000000004cf"; // q134 完成条件（doneVar==1）
    public const string MessengerLetterBaseTpl = "61904c9df62c89219a56e034"; // 原生「密封的信件」Sealed letter（文档指定照抄此物品）
    public const string Quest33DoneVar = "65a000000000000000000430";  // q33 对话走完 Profile 变量
    public const string Quest36DoneVar = "65a000000000000000000431";  // q36 对话走完 Profile 变量
    public const string Quest38DoneVar = "65a000000000000000000432";  // q38 对话走完 Profile 变量
    public const string Quest40DoneVarId = "65a000000000000000000435";  // q40 对话走完 Profile 变量
    // 条件/奖励池：0470..049f（q33-q38 + story13-15 条件与奖励；48 个，段位 7/8/9 全为合法 hex）
    private static readonly string[] Z = MakeIds("65a0000000000000000004", '7', 48);
    // 对话 id 池（每条对话行消耗 2 id + 每个动作 1 id；段位序列必须停在 'f' 之前，避开 ASCII ':'）
    // 段位跨 '9'->'a' 之间存在 ':;<=>?@' 非法字符，必须 Concat 两段（U 池同款做法）
    private static readonly string[] QA33 = MakeIds("65a0000000000000000005", '0', 144).Concat(MakeIds("65a0000000000000000005", 'a', 32)).ToArray(); // q33 对话：0500..058f + 05a0..05bf
    private static readonly string[] QA36 = MakeIds("65a0000000000000000006", '0', 144).Concat(MakeIds("65a0000000000000000007", '9', 16)).Concat(MakeIds("65a0000000000000000007", 'a', 16)).Concat(MakeIds("65a0000000000000000005", 'c', 64)).ToArray(); // q36 对话：0600..068f + 0790..079f + 07a0..07af + 05c0..05ff（v2.53 扩池 176→240：新文本 58 节点约需 190+；追加段在池尾，旧 id 不漂移）
    private static readonly string[] QA38 = MakeIds("65a0000000000000000006", 'a', 96).Concat(MakeIds("65a0000000000000000007", '0', 144)).ToArray(); // q38 对话：06a0..06ff + 0700..078f
    private static readonly string[] QA40 = MakeIds("65a0000000000000000008", '0', 144).Concat(MakeIds("65a0000000000000000008", 'a', 96)).ToArray(); // q40 对话：0800..088f + 08a0..08ff（v2.37 独立池，不再与 q38 共用元素 id）
    private static readonly string[] QA45 = MakeIds("65a0000000000000000009", '0', 144).Concat(MakeIds("65a0000000000000000009", 'a', 96)).ToArray(); // q45 对话：0900..098f + 09a0..09ff（v3.3 独立池）
    // v3.5：三个闲聊任务对话池（独立池）
    private static readonly string[] QA55 = MakeIds("65a000000000000000000a", '0', 144).Concat(MakeIds("65a000000000000000000a", 'a', 96)).ToArray(); // q55：0a00..0a8f + 0aa0..0aff
    private static readonly string[] QA88 = MakeIds("65a000000000000000000b", '0', 144).Concat(MakeIds("65a000000000000000000b", 'a', 96)).ToArray(); // q88：0b00..0b8f + 0ba0..0bff
    private static readonly string[] QA99 = MakeIds("65a000000000000000000c", '0', 144).Concat(MakeIds("65a000000000000000000c", 'a', 96)).ToArray(); // q99：0c00..0c8f + 0ca0..0cff
    // v3.10.1：QA134 池改用 0e 段（base 第 22 位 = 'e'，段字符 0..8 全为数字，144 个全合法）。
    // 原写法 base…03 + 段字符 'd'：d/e/f 三段（48 个）之后进入 'g'..'l' 非法 hex，对话分配到第 49 个 id 即抛
    // “ObjectId contains invalid hex characters”，导致 q134 对话注册失败。
    private static readonly string[] QA134 = MakeIds("65a000000000000000000e", '0', 144).ToArray(); // q134 对话：0e00..0e8f（144 个全合法）

    // ===== 12.24：结局分支对话任务（q250~q253 五选一 + q263 / q262 繁花雨 / q260 沫染尘）=====
    public const string Quest250Id = "65a000000000000000000439"; // q250 新生
    public const string Quest251Id = "65a00000000000000000043a"; // q251 天岚
    public const string Quest252Id = "65a00000000000000000043b"; // q252 祈求
    public const string Quest253Id = "65a00000000000000000043c"; // q253 破碎
    public const string Quest263Id = "65a00000000000000000043d"; // q263 靡靡之音
    public const string Quest262Id = "65a00000000000000000043e"; // q262 繁花雨
    public const string Quest260Id = "65a00000000000000000043f"; // q260 沫染尘
    public const string Quest250DoneVar = "65a000000000000000000450";
    public const string Quest251DoneVar = "65a000000000000000000451";
    public const string Quest252DoneVar = "65a000000000000000000452";
    public const string Quest253DoneVar = "65a000000000000000000453";
    public const string Quest263DoneVar = "65a000000000000000000454";
    public const string Quest262DoneVar = "65a000000000000000000455";
    public const string Quest260DoneVar = "65a000000000000000000456";
    public const string Gate250Var = "65a000000000000000000460";
    public const string Gate251Var = "65a000000000000000000461";
    public const string Gate252Var = "65a000000000000000000462";
    public const string Gate253Var = "65a000000000000000000463";
    public const string Gate263Var = "65a000000000000000000464";
    public const string Gate262Var = "65a000000000000000000465";
    public const string Gate260Var = "65a000000000000000000466";
    public const string UnifiedBranchDoneVar = "65a000000000000000000443"; // 任一分支持色 Success → 1（q39 AFS 用）
    public const string NecklaceHeldVar = "65a000000000000000000442";     // 持有 Aster 项链（任何持有，不移除）→ 1
    public const string JewelryBoughtVar = "65a000000000000000000444";    // q262/q260 选「珠宝店」→ 1
    public const string InheritorAchievementId = "65a0000000000000000004a0"; // 12.24：成就「继承者」（完成 q40 春日）
    private const string LeafSeductiveAchievementId = "65a0000000000000000004a2"; // Leaf 成就「靡靡之音」
    private const string LeafFlowerRainAchievementId = "65a0000000000000000004a3"; // Leaf 成就「繁花雨」
    // Leaf mod 跨 mod 变量（Profile.Variables）
    private const string LeafOathVar = "65a00000000000000000f090";        // 1 重伤存活 / 2 死亡
    private const string LeafFinalPathVar = "65a00000000000000000f093";   // 1 原地 / 2 下船
    private const string LeafLegacySerumVar = "65a00000000000000000f094"; // 1 交了破碎者的遗产
    private const string LeafBranchVar = "65a00000000000000000f0b0";      // 0 无 / 1 旧 q249 / 2 原地 / 3 下船
    private const string LeafQuest249Id = "65a00000000000000000f071";
    // 条件 id 池（1e00..1e1f）
    private static readonly string[] QN = MakeIds("65a000000000000000001e", '0', 32);
    private static readonly string[] QA250 = MakeIds("65a000000000000000000f", '0', 144).Concat(MakeIds("65a000000000000000000f", 'a', 96)).Concat(MakeIds("65a0000000000000000010", '0', 144)).Concat(MakeIds("65a0000000000000000010", 'a', 96)).ToArray();
    private static readonly string[] QA251 = MakeIds("65a0000000000000000011", '0', 144).Concat(MakeIds("65a0000000000000000011", 'a', 96)).Concat(MakeIds("65a0000000000000000012", '0', 144)).Concat(MakeIds("65a0000000000000000012", 'a', 96)).ToArray();
    private static readonly string[] QA252 = MakeIds("65a0000000000000000013", '0', 144).Concat(MakeIds("65a0000000000000000013", 'a', 96)).Concat(MakeIds("65a0000000000000000014", '0', 144)).Concat(MakeIds("65a0000000000000000014", 'a', 96)).ToArray();
    private static readonly string[] QA253 = MakeIds("65a0000000000000000015", '0', 144).Concat(MakeIds("65a0000000000000000015", 'a', 96)).Concat(MakeIds("65a0000000000000000016", '0', 144)).Concat(MakeIds("65a0000000000000000016", 'a', 96)).ToArray();
    private static readonly string[] QA263 = MakeIds("65a0000000000000000017", '0', 144).Concat(MakeIds("65a0000000000000000017", 'a', 96)).Concat(MakeIds("65a0000000000000000018", '0', 144)).Concat(MakeIds("65a0000000000000000018", 'a', 96)).ToArray();
    private static readonly string[] QA262 = MakeIds("65a0000000000000000019", '0', 144).Concat(MakeIds("65a0000000000000000019", 'a', 96)).Concat(MakeIds("65a000000000000000001a", '0', 144)).Concat(MakeIds("65a000000000000000001a", 'a', 96)).ToArray();
    private static readonly string[] QA260 = MakeIds("65a000000000000000001b", '0', 144).Concat(MakeIds("65a000000000000000001b", 'a', 96)).Concat(MakeIds("65a000000000000000001c", '0', 144)).Concat(MakeIds("65a000000000000000001c", 'a', 96)).ToArray();

    // 访问对话自动入口行专用 id（0400..041f 段；…400 曾被已删除的 qmidway 结局对话占用，现空置）。
    // v4.10.0 扩池：追加 04f0..04ff 段（q14.22 入口行占 DA[32..34]=04f0..04f2），旧索引 DA[0..31] 不漂移。
    private static readonly string[] DA = MakeIds("65a0000000000000000004", '0', 32).Concat(MakeIds("65a0000000000000000004", 'f', 16)).ToArray();

    // v4.10.7：12.24 结局对话（q250..q260）访问主界面自动入口专用 id（0d00..0d1f 段）
    private static readonly string[] END = MakeIds("65a000000000000000000d", '0', 32);

    // ===== v4.10.0：q13.5「大扫除时间」（q13.1 后解锁、任意撤离一次、奖励含服务端藏身处全设施满级）
    // 与 q14.22 闲聊（Leaf 解锁后出现的主界面闲聊，走完一次永久消失）=====
    public const string Quest135CleanId = "65a0000000000000000004d0";        // q13.5 任务 id
    public const string Q135CleanAFSCondId = "65a0000000000000000004d1";     // q13.5 AFS（q13.1 Success）
    public const string Q135CleanAFFCondId = "65a0000000000000000004d2";     // q13.5 完成计数条件 id
    public const string Q135CleanCounterId = "65a0000000000000000004d3";     // q13.5 计数器 id
    public const string Q135CleanExitSubId = "65a0000000000000000004d4";     // q13.5 撤离子条件 id
    public const string Q135CleanExpRewardId = "65a0000000000000000004d5";   // q13.5 经验奖励 id
    public const string Q135CleanStandRewardId = "65a0000000000000000004d6"; // q13.5 好感奖励 id
    public const string Quest1422Id = "65a0000000000000000004e0";            // q14.22 任务 id
    public const string Quest1422DoneVar = "65a0000000000000000004e1";       // q14.22 完成变量（对话 complete 写 1）
    public const string Q1422AFFCondId = "65a0000000000000000004e2";         // q14.22 完成条件（doneVar==1）
    public const string Q1422LeafGateCondId = "65a0000000000000000004e3";    // q14.22 AFS（Leaf q211 Success ⟺ Leaf 商人解锁）
    // 12.26：Aster 重写开场（q1 初始，隐藏对话任务）与 q3 信物（隐藏对话任务）
    public const string Quest1DoneVar = "65a0000000000000000004e4";          // q1 完成变量（对话 complete 写 1）
    public const string Q1AFFCondId = "65a0000000000000000004e5";            // q1 完成条件（doneVar==1）
    public const string Quest3DoneVar = "65a0000000000000000004e6";          // q3 完成变量（对话 complete 写 1）
    public const string Q3AFFCondId = "65a0000000000000000004e7";            // q3 完成条件（doneVar==1）
    public const string Q1ExpRewardId = "65a0000000000000000004e8";          // q1 经验奖励 id
    public const string Q1StandRewardId = "65a0000000000000000004e9";        // q1 好感奖励 id
    public const string Q1RubRewardId = "65a0000000000000000004ea";          // q1 卢布奖励 id
    // LeafTrader 的 q211「沉默之人」任务 id（跨 mod 引用：Leaf 未装时该任务模板不存在，
    // QuestStatusCondition 永不满足 → q14.22 对无 Leaf 的档案天然不出现，无需防御分支）
    public const string LeafQuest211Id = "65a00000000000000000f006";
    // q14.22 对话池：0e 段续号（QA134 用 0e00..0e8f；此处 0e90..0e9f + 0ea0..0eff 共 112 个，不冲突）。
    // q1422 对话图（15 节点 + complete 双变体行 + 选项/退出动作）约需 55 个，112 留足余量。
    private static readonly string[] QA1422 = MakeIds("65a000000000000000000e", '9', 16).Concat(MakeIds("65a000000000000000000e", 'a', 96)).ToArray();
    // 12.26：新版开场（q1）与信物（q3）对话池，各 512 个合法 hex id；1d/1f/20/21 段未占用（1e 已被 QN 占用，避开）。
    private static readonly string[] QA1 = MakeIds("65a000000000000000001d", '0', 144).Concat(MakeIds("65a000000000000000001d", '9', 16)).Concat(MakeIds("65a000000000000000001d", 'a', 96))
        .Concat(MakeIds("65a0000000000000000020", '0', 144)).Concat(MakeIds("65a0000000000000000020", '9', 16)).Concat(MakeIds("65a0000000000000000020", 'a', 96)).ToArray();
    private static readonly string[] QA3 = MakeIds("65a000000000000000001f", '0', 144).Concat(MakeIds("65a000000000000000001f", '9', 16)).Concat(MakeIds("65a000000000000000001f", 'a', 96))
        .Concat(MakeIds("65a0000000000000000021", '0', 144)).Concat(MakeIds("65a0000000000000000021", '9', 16)).Concat(MakeIds("65a0000000000000000021", 'a', 96)).ToArray();

    // v2.39：继承者结局——借用原版「为了全人类」结局（UI/音乐/判定全沿用原版），仅在结算下发时
    // 按 q39 是否完成动态替换 标题/徽章插图/文字说明；q39 未完成的存档走原版 门票链 看到原版结局。
    public const string VanillaForHumanityQuestId = "67bdf8c066ca1d79a202463a";     // 原版 ForHumanity 结局任务（q39 完成后借其 Started 打开门禁）
    public const string VanillaEndingTicketChapterId = "68da33fe00868edcb6025ac4";  // 原版「门票」章节容器
    public const string VanillaForHumanityEndingId = "68a6e8f1a7455e5e23099ad8";    // 原版为了全人类 结局条目 id（localization/list 请求携带）
    public const string VanillaForHumanitySystemName = "EscapedFromTarkovForHumanity"; // 结局本地化键前缀
    public const string AsterHeirBadgeImagePath = "/files/quest/icon/aster/aster";  // 结局徽章插图（占位=章节图 Aster.png，可换专属图）
    public const string Chapter1IconPath = "/files/quest/icon/aster/chapter_icon_aster"; // 第一章「忘川归人，踏雪寻春」故事章节图标
    public const string Chapter2IconPath = "/files/quest/icon/aster/chapter_icon_irina"; // 第二章「第一及最后一位继承者」故事章节图标
    public const string TerraGroupEvidenceCaseTpl = "67c033719dacd7c19f0f9f46"; // 装有 TerraGroup 罪证的 Alpha-1 安全箱（救世主结局链物品，原版 ForHumanity Started 奖励同款）
    public const string Sj1Tpl = "5c0e531286f7747fa54205c2"; // SJ1 TGLabs 战斗兴奋剂注射器（纯净针剂克隆基底）
    public const string AsterPureStimTpl = "65a0000000000000000001a9"; // Aster的纯净针剂（SJ1 克隆，q30 商店解锁）
    public const string BuffsAsterPure = "Buffs_AsterPure";            // 纯净针剂 buff：45s 强化 + 延迟 120s 后 300s 虚弱
    public const string PureStimAssortId = "65a0000000000000000003f7"; // 纯净针剂商店售卖实例 id（q30 解锁，固定限购 1）
    private static readonly string[] AU = MakeIds("65a0000000000000000004", 'a', 16); // AssortmentUnlock 奖励 id 池
    public const string AsterPouchTpl = "65a0000000000000000001a0";   // Aster的小包（钱包原类 SimpleContainer，3x3 全物品，死亡不掉落）
    public const string PouchAssortId = "65a0000000000000000003f8";   // 小包旧货架条目 id（v2.54 已从商店下架，仅存档历史引用用）
    public const string Quest41Id = "65a000000000000000000436";       // q41 暗格（q8 后开放，上交双钱包解锁小包）
    public const string WalletTpl = "6937eccbfd921faceb0dfecd";       // 路易伪登豪华钱包（克隆基底：外观与 3x3 网格）
    // 客户端按 JsonTypes.TypeTable[模板._parent] 决定实例化类：SimpleContainer 才有网格 UI（钱包同款）。
    // 臂带类 5b3f15d4 会实例化成无网格的原版臂带类（打不开）；Equipment 大类是旧版错挂导致全部异常的根因。两个都不能用。
    public const string PouchCategoryId = "5795f317245977243854e041"; // SimpleContainer 类（钱包的父类，保持不变）
    public const string ItemRootCategoryId = "54009119af1c881c07000029"; // Item 根类（网格过滤放开的“全物品”）
    public const string EquipmentRootTpl = "55d7217a4bdc2d86028b456d"; // 角色装备根模板“默认物品栏”（ArmBand 槽位过滤所在）
    // 死亡/失联/左局保留 = 服务端 lostondeath.json equipment.ArmBand=false（默认已满足），内容物随子树一并保留，无需代码
    private static readonly string[] P41 = MakeIds("65a0000000000000000004", 'b', 16); // q41 条件/奖励 id 池

    // ===== v2.55：q42 晚餐 / q43 大啖食粮（原版访问类目标，拜访商店/食品仓库即完成）=====
    public const string Quest42Id = "65a000000000000000000437";       // q42 晚餐（q14.5 后开放，街区四商店各访问一次）
    public const string Quest43Id = "65a000000000000000000438";       // q43 因此，你毋须畏惧黑暗，大啖食粮之刻已至（q42 后开放，储备站食品仓库访问）
    public const string ProduktZone1 = "quest_produkt1";              // 原版「美味香肠」四商店触发器（Nikitskaya大街 Shestyorochka）
    public const string ProduktZone2 = "quest_produkt2";              // Primorsky大道 Sparja
    public const string ProduktZone3 = "quest_produkt3";              // Pinewood酒店 Sparja
    public const string ProduktZone4 = "quest_produkt4";              // Concordia区 Goshan
    public const string ReserveFoodZone = "huntsman_029";             // 原版「储备」地下食品仓库触发器
    public const string Q15StartCondId = "65a0000000000000000004db"; // q15 仪式 AFS 条件（保留原 ID，禁止再复用 04d0..04df 段）
    // q42/q43 专用 ID 池：07c0..07df，整段未与任何既有任务/奖励/对话 ID 重叠。
    // 注意：VisitPlace 必须包在 CounterCreator 的 counter.conditions 里，不能直接当 AFF 条件，否则客户端接取即完成。
    private static readonly string[] Dinner = MakeIds("65a0000000000000000007", 'c', 32);

    private static readonly string[] C = MakeIds('c', 80); // 仅 C[0..63]（c/d/e/f 段）是合法 hex；'g' 段 C[64..79] 非法（MongoId 构造抛异常），禁止使用！q6 用至 C[61]，q9 用至 C[63]——池已满
    private static readonly string[] D = MakeIds('4', 56); // 40..77，q3 补奖励用至 D[42]，q9 用至 D[44]，q10 用至 D[51]
    private static readonly string[] K = MakeIds('0', 20); // 00..13（QuestConditionCounter.Id，string 但用合法 hex 更稳）
    private static readonly string[] M = MakeIds('2', 30); // 20..3d（武器子物品实例 ID）
    private static readonly string[] N = MakeIds('8', 16); // 80..8f（沙鹰机械准星实例 ID）
    private static readonly string[] E = MakeIds('9', 16); // 90..9f（主线章节框架条件 ID）
    private static readonly string[] F = MakeIds('7', 16); // 70..7f（访问对话 ID）
    private static readonly string[] P = MakeIds('3', 26); // 30..3f（q10/q11）+ 40..49（q10.5..q14 条件 ID，跨任务奖励段不重叠）
    private static readonly string[] G = MakeIds('6', 16); // 60..6f（q10/q11 奖励 ID）
    private static readonly string[] H = MakeIds('a', 32); // a0..bf（访问对话：闲聊/商店/任务/离开）
    private static readonly string[] J = MakeIds('d', 16); // d0..df（q10.5..q13.1 奖励 ID，跨任务条件段不重叠）
    private static readonly string[] Q = MakeIds('e', 32); // e0..ff（v2.18 新任务条件/奖励 ID，跨任务复用）
    private static readonly string[] R = MakeIds(RIdBase, '0', 96); // 前缀 …02 + 00..5f（q18-q25 条件/奖励：R[72..73] q24，R[74..78] q25）
    private static readonly string[] T = MakeIds(RIdBase, '6', 16); // q26/q27 条件/奖励（0260..026f）
    private static readonly string[] S = MakeIds(RIdBase, '7', 48).Concat(MakeIds(RIdBase, 'a', 96)).ToArray(); // q26 对话 id：0270..029f + 02a0..02ff（144 合法 hex）
    private static readonly string[] U = MakeIds(IdBase3, '2', 128).Concat(MakeIds(IdBase3, 'a', 16)).ToArray(); // q28 对话 id：0320..039f + 03a0..03af（144 个合法 hex，避开 ASCII ':'）
    private static readonly string[] V = MakeIds(IdBase3, 'b', 16); // q7.5 完整沙鹰配件实例：03b0..03bf
    private static readonly string[] W = MakeIds(IdBase3, 'c', 48); // q28/q29/q30 条件/奖励：03c0..03ef

    private static string[] MakeIds(char segment, int count)
    {
        return MakeIds(NewIdBase, segment, count);
    }

    private static string[] MakeIds(string baseId, char segment, int count)
    {
        string[] arr = new string[count];
        for (int i = 0; i < count; i++)
        {
            char segChar = (char)(segment + i / 16);
            arr[i] = baseId + segChar + (i % 16).ToString("x");
        }
        return arr;
    }

    private readonly ISptLogger<AsterTraderLoad> _logger;
    private readonly ModHelper _modHelper;
    private readonly ImageRouter _imageRouter;
    private readonly CustomItemService _customItemService;
    private readonly CustomQuestService _customQuestService;
    private readonly TradersTable _tradersTable;
    private readonly TemplateTable _templateTable;
    private readonly LocaleTable _localeTable;
    private readonly LocationTable _locationTable;
    private readonly TraderConfig _traderConfig;
    private readonly InsuranceConfig _insuranceConfig;
    private readonly TimeUtil _timeUtil;
    private readonly ICloner _cloner;
    private readonly GlobalTable _globalTable;
    private readonly PatchManager _patchManager;
    private readonly ProfileHelper _profileHelper;
    private readonly QuestHelper _questHelper;
    private readonly SaveServer _saveServer;
    private readonly RagfairConfig _ragfairConfig;
    private readonly MailSendService _mailSendService;
        private QuestConfigFile? _questConfig;
    private ShopResupplyConfig? _shopResupply;
    private static int _preCondCounter = 0;
    // v2.35：商人基础文本（tasks_config.json -> traderTexts 覆盖；缺省用代码默认值）
    private TraderTextsConfig _traderTexts = new();
    private string? _modFolder;

    public AsterTraderLoad(ISptLogger<AsterTraderLoad> logger, ModHelper modHelper, ImageRouter imageRouter,
        CustomItemService customItemService, CustomQuestService customQuestService, TradersTable tradersTable,
        TemplateTable templateTable, LocaleTable localeTable, LocationTable locationTable, TraderConfig traderConfig,
        InsuranceConfig insuranceConfig, TimeUtil timeUtil, ICloner cloner, GlobalTable globalTable, PatchManager patchManager,
        ProfileHelper profileHelper, QuestHelper questHelper, SaveServer saveServer, RagfairConfig ragfairConfig,
        MailSendService mailSendService, HttpResponseUtil httpResponseUtil, SPTarkov.Server.Core.Utils.JsonUtil jsonUtil,
        EventOutputHolder eventOutputHolder)
    {
        _logger = logger;
        _modHelper = modHelper;
        _imageRouter = imageRouter;
        _customItemService = customItemService;
        _customQuestService = customQuestService;
        _tradersTable = tradersTable;
        _templateTable = templateTable;
        _localeTable = localeTable;
        TraderAccess.LocaleTable = localeTable;
        TraderAccess.TokenCapture = TraderAccess.RecordAsterToken;
        _locationTable = locationTable;
        _traderConfig = traderConfig;
        _insuranceConfig = insuranceConfig;
        _timeUtil = timeUtil;
        _cloner = cloner;
        _globalTable = globalTable;
        _patchManager = patchManager;
        _profileHelper = profileHelper;
        _questHelper = questHelper;
        _saveServer = saveServer;
        _ragfairConfig = ragfairConfig;
        _mailSendService = mailSendService;
        TraderAccess.EventOutputHolder = eventOutputHolder; // 2026-12-27：章节笔记增量 NewQuestNotes
        TraderAccess.HttpResponder = httpResponseUtil; // v4.3.0：寄卖拒绝响应
        TraderAccess.Json = jsonUtil;                  // v4.3.0：供货单序列化（含 MongoId/Upd 转换器）
    }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        string modFolder = _modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
        _modFolder = modFolder;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.Info("[Aster] AsterTrader v4.10.7 loading, mod folder: " + modFolder);
        LoadQuestConfig(modFolder);
        // v4.2.2：必须在任何物品创建之前加载——物品的语言覆盖在 CreateItem 时套用，
        // 加载晚了会让 data/locales 对物品不生效、名称回落 DLL 内置默认文本
        LoadLocaleFiles(modFolder);
        LoadSupplyConfig(modFolder); // v4.3.0：寄卖供货配置

        LoadBuffsFromJson(modFolder);
        CreateAsterIbuprofen();
        CreateAsterBlood();
        CreateBalletPoster();
        CreateAsterNecklace();
        CreateAsterClue();
        CreateAsterParrot();
        CreateAsterResearchFile();
        CreateAsterCultNote();
        CreateAsterArmorPlate();
        CreateAsterOldLetter();
        CreateAsterMasterKey();
        CreateAsterCombatStim();
        CreateAsterRestoreStim();
        CreateAsterPureStim();
        CreateAsterPouch();
        CreateAsterToffee();
        CreateAsterDeagleAmmo();
        CreateAsterDeagleMag14();
        CreateAster50Cal();
        CreateAsterCultAmulet();
        CreateAsterCultAmulet2();
        CreateAsterReserveCultAmulet();
        CreateAsterReserveCultAmulet2();
        CreateAsterRitualAmulet();
        CreateAsterPropranolol();
        CreateAsterStreetPropranolol();
        CreateAsterSedative();
        CreateAsterTrazodone();
        CreateAsterRejectionSerum();
        CreateAsterResearcherNote();
        CreateAsterBlankCard();
        CreateAsterSpecialSyringe();
        CreateAsterSalineSolution();
        CreateAsterBiometricKeycard();
        CreateMessengerLetter();
        CreateIrinaNecklace();
        GrantUniversalMapAccess();
        EnforceV14ItemProps(AsterIbuprofenTpl);
        EnforceV14ItemProps(AsterBloodTpl);
        EnforceV14ItemProps(BalletPosterTpl);
        EnforceV14ItemProps(AsterNecklaceTpl);
        EnforceV14ItemProps(AsterCombatStimTpl);
        EnforceV14ItemProps(AsterRestoreStimTpl);
        EnforceClueProps();
        EnforceParrotProps();
        RegisterAsterItemsInHandbook();

        TraderBase baseJson = _modHelper.GetJsonDataFromModFile<TraderBase>("data", "base.json");
        if (baseJson.Avatar != null)
        {
            _imageRouter.AddRoute(baseJson.Avatar.Replace(".jpg", ""), IoPath.Combine(modFolder, "data", "avatar.jpg"));
        }

        RegisterQuestImages(modFolder);

        // v3.7.2：商店补货间隔可配置——items_trader.json 的 shopResupply 段（秒），缺省维持 7200（2小时）
        int resupplyMin = Math.Max(1, _shopResupply?.SecondsMin ?? 7200);
        int resupplyMax = Math.Max(resupplyMin, _shopResupply?.SecondsMax ?? resupplyMin);
        _traderConfig.UpdateTime.Add(new UpdateTime
        {
            Name = "aster",
            TraderId = baseJson.Id,
            Seconds = new MinMax<int>(resupplyMin, resupplyMax)
        });
        Detail("[Aster] 商店补货间隔: " + resupplyMin + "s ~ " + resupplyMax + "s (items_trader.json shopResupply)");

        Trader trader = new Trader
        {
            Base = _cloner.Clone<TraderBase>(baseJson)!,
            Assort = new TraderAssort
            {
                Items = new List<Item>(),
                BarterScheme = new Dictionary<MongoId, List<List<BarterScheme>>>(),
                LoyalLevelItems = new Dictionary<MongoId, int>()
            },
            Dialogue = new Dictionary<string, List<string>?>
            {
                // v4.2.0：保险消息改为模板键（AddTraderLocales 里按语言注册实际文本，客户端自行解析）
                ["insuranceStart"] = new List<string> { TraderId + " insuranceStart" },
                ["insuranceFound"] = new List<string> { TraderId + " insuranceFound" },
                ["insuranceFailed"] = new List<string> { TraderId + " insuranceFailed" },
                ["insuranceExpired"] = new List<string>()
            },
            QuestAssort = new Dictionary<string, Dictionary<MongoId, MongoId>>
            {
                ["started"] = new Dictionary<MongoId, MongoId>(),
                ["success"] = new Dictionary<MongoId, MongoId>
                {
                    [new MongoId(IbuprofenAssortId)] = new MongoId(Quest5Id),
                    [new MongoId(BloodAssortId)] = new MongoId(Quest7Id),
                    [new MongoId(RestoreStimAssortId)] = new MongoId(Quest131Id), // 复原针剂在 q13.1 战斗针剂完成后解锁
                    [new MongoId(MasterKeyAssortId)] = new MongoId(Quest8Id),
                    [new MongoId(CombatStimAssortId)] = new MongoId(Quest131Id),
                    [new MongoId(DeagleAssortId)] = new MongoId(Quest75Id),
                    [new MongoId(DeagleMagAssortId)] = new MongoId(Quest75Id),
                    [new MongoId(DeagleAmmoAssortId)] = new MongoId(Quest75Id),
                    [new MongoId(BiometricAssortId)] = new MongoId(Quest30Id),
                    [new MongoId(RejectionSerumAssortId)] = new MongoId(Quest30Id),
                    [new MongoId(PureStimAssortId)] = new MongoId(Quest30Id),
                    [new MongoId(ToffeeAssortId)] = new MongoId(Quest5Id) // 太妃糖：约定任务(q5)完成后解锁
                    // v2.54：PouchAssortId 解锁映射已删——小包不再商店出售，改为 q41 直接奖励
                },
                ["fail"] = new Dictionary<MongoId, MongoId>()
            }
        };

        if (!_tradersTable.TryAdd(baseJson.Id, trader))
        {
            _logger.Warning("[Aster] Trader already exists, updating only: " + (string)baseJson.Id);
            _tradersTable[baseJson.Id] = trader;
        }
        else
        {
            Detail("[Aster] Trader registered: " + (string)baseJson.Id);
        }

        AddTraderLocales(baseJson);

        TraderAssort assortJson = _modHelper.GetJsonDataFromModFile<TraderAssort>("data", "assort.json");
        _tradersTable[baseJson.Id].Assort = assortJson;
        Detail("[Aster] Assort applied, offer count: " + assortJson.Items.Count);
        // v2.38：此处货架刚从 assort.json 读入、尚未被任何全局修改触碰——深拷贝留底，
        // 客户端货架一律以“快照 × 好感倍率”重写，SVM 之类的全体商人库存修改对 Aster 无效
        TraderAccess.AsterTraderId = baseJson.Id;

        CreateQuestChapterFramework();
        CreateStoryQuest1();
        CreateStoryQuest2();
        CreateStoryQuest3();
        CreateStoryQuest4();
        CreateStoryQuest5();
        CreateStoryQuest9();
        CreateStoryQuest10();
        CreateStoryQuest12();
        CreateQuest0();
        CreateQuest1();
        CreateQuest25();
        CreateQuest3();
        CreateQuest4();
        CreateQuest55();
        CreateQuest5();
        CreateQuest6();
        CreateQuest65();
        CreateQuest7();
        CreateQuest88();
        CreateQuest8();
        CreateQuest99();
        CreateQuest134();
        CreateQuest9();
        CreateQuest10();
        CreateQuest105();
        CreateQuest11();
        CreateQuest115();
        CreateQuest45();
        CreateQuest12();
        CreateQuest13();
        CreateQuest131();
        CreateQuest135();
        CreateQuest133();
        CreateQuest75();
        CreateQuest14();
        CreateQuest145();
        CreateQuest15Ritual();
        CreateQuest16();
        CreateQuest17();
        CreateQuest42();
        CreateQuest43();
        CreateQuest18();
        CreateQuest19();
        CreateQuest21();
        CreateQuest24();
        CreateQuest25Med();
        CreateQuest26();
        CreateQuest27();
        CreateQuestChapter2Framework();
        CreateStoryQuest6();
        CreateStoryQuest7();
        CreateStoryQuest8();
        CreateStoryQuest11();
        CreateVisitDialogue();
        CreateQuest26Dialogue();
        CreateQuest28();
        CreateQuest28Dialogue();
        CreateQuest33Dialogue();
        CreateQuest36Dialogue();
        CreateQuest38Dialogue();
        CreateQuest40Dialogue();
        CreateQuest45Dialogue();
        CreateQuest55Dialogue();
        CreateQuest88Dialogue();
        CreateQuest99Dialogue();
        CreateQuest134Dialogue();
        CreateQuest1422();
        CreateQuest1422Dialogue();
        CreateQuest1Dialogue();
        CreateQuest3Dialogue();
        CreateQuest250Dialogue();
        CreateQuest251Dialogue();
        CreateQuest252Dialogue();
        CreateQuest253Dialogue();
        CreateQuest263Dialogue();
        CreateQuest262Dialogue();
        CreateQuest260Dialogue();
        CreateQuest29();
        CreateQuest30();
        CreateQuest31();
        CreateQuest33();
        CreateQuest34();
        CreateQuest35();
        CreateQuest37();
        CreateStoryQuest13();
        CreateStoryQuest14();
        CreateStoryQuest15();
        CreateStoryQuest16();
        CreateQuest36();
        CreateQuest38();
        CreateQuest39();
        CreateQuest40();
        CreateEndingQuests();
        RegisterInheritorAchievement();
        CreateQuest41();

        InjectTicketGateStartConditions();
        ApplyItemPropsOverrides();
        // v4.10.6：半自动改全自动功能已拆出为独立轻量 mod（AutoWeapon），此处不再调用。
        if (_templateTable.Items.TryGetValue(new MongoId("65a0000000000000000001b0"), out TemplateItem ammoFinal) && ammoFinal.Properties != null)
        {
            Detail($"[Aster] 沙鹰子弹属性（最终生效）: 后坐力 {ammoFinal.Properties.AmmoRec} / 发热 {ammoFinal.Properties.HeatFactor}（items_trader.json props 可改）");
        }
        InjectAsterClueSpawns();
        InjectAsterParrotSpawns();
        InjectAsterStorySpawns();
        InjectAsterToffeeSpawns();
        ResetQ41LegacyCounters();

        // v4.9.7：保险整包掷骰概率——从 base.json insurance 读取（整包全回保 / 整包不回 二选一）
        //   return_chance_percent           = 好感 1 级概率（默认 50）
        //   return_chance_percent_loyalty2  = 好感 2 级概率（默认 80）
        //   return_chance_percent_loyalty3  = 好感 3 级及以上概率（默认 100）
        // v4.9.8：开发者测试开关——unlock_all_quests=true 时（quest/list 同步入口）把所有 Aster 任务置为可接，
        // 便于在“全任务可接”的开发者存档里逐条测试任务；默认关闭，正常游玩请勿开启。
        int chance1 = 50, chance2 = 80, chance3 = 100;
        bool unlockAll = false;
        try
        {
            string basePath = System.IO.Path.Combine(_modFolder, "data", "base.json");
            if (File.Exists(basePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(basePath));
                if (doc.RootElement.TryGetProperty("insurance", out var ins))
                {
                    chance1 = ReadChance(ins, "return_chance_percent", chance1);
                    chance2 = ReadChance(ins, "return_chance_percent_loyalty2", chance2);
                    chance3 = ReadChance(ins, "return_chance_percent_loyalty3", chance3);
                }
                if (doc.RootElement.TryGetProperty("unlock_all_quests", out var unlockEl)
                    && unlockEl.ValueKind == JsonValueKind.True)
                {
                    unlockAll = true;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warning($"[Aster] 读取 insurance 整包概率失败，使用默认 50/80/100: {ex.Message}");
        }
        AsterInsuranceRoll.Level1Chance = chance1;
        AsterInsuranceRoll.Level2Chance = chance2;
        AsterInsuranceRoll.Level3Chance = chance3;
        _insuranceConfig.ReturnChancePercent[baseJson.Id] = chance1; // 兜底：整包补丁未启用时仍按 L1 概率逐件
        Detail($"[Aster] 保险整包概率: 好感1级 {chance1}% / 2级 {chance2}% / 3级+ {chance3}%");
        TraderAccess.UnlockAllQuests = unlockAll;
        if (unlockAll)
        {
            Detail("[Aster] 开发者解锁开关: 开（unlock_all_quests=true）——全部 Aster 任务将在任务列表同步时置为可接");
        }
        EnforceAsterRagfairBlacklist();
        EnforceToffeeSellRules();

        TraderAccess.Traders = _tradersTable;
        TraderAccess.TemplateTable = _templateTable;

        // v4.3.0：记录货架自售商品 tpl（寄卖黑名单——货架已有的东西不再回供）
        Trader? asterTraderForBlacklist = _tradersTable.GetTrader(new MongoId(TraderId));
        if (asterTraderForBlacklist?.Assort?.Items != null)
        {
            foreach (Item it in asterTraderForBlacklist.Assort.Items)
            {
                if (it.ParentId == "hideout")
                {
                    TraderAccess.BaseShopTpls.Add(it.Template);
                }
            }
            Detail("[Aster] 寄卖黑名单: 货架自售商品 " + TraderAccess.BaseShopTpls.Count + " 种");
        }
        TraderAccess.Quest5Id = Quest5Id;
        TraderAccess.ProfileHelper = _profileHelper;
        TraderAccess.QuestHelper = _questHelper;
        TraderAccess.SaveServer = _saveServer;
        TraderAccess.InsuranceConfig = _insuranceConfig;
        TraderAccess.Cloner = _cloner;
        TraderAccess.Logger = _logger;
        TraderAccess.MailSender = _mailSendService;
        // 直接由本 mod 程序集（AsterTrader）启用补丁。
        // 注意：PatchManager.EnablePatches() 内部从 SPTarkov.Reflection 程序集调用
        // AbstractPatch.Enable(Harmony)->Enable()，而 public Enable() 有 ownersAssembly 校验
        // （GetCallingAssembly 必须等于构造补丁时的程序集），跨程序集调用会静默 return，
        // 导致补丁完全不生效。改为在本程序集内直接调用 public Enable()，使调用方程序集匹配。
        EnablePatch(new ExcludeAsterLootPatch());
        EnablePatch(new EndingLocalizationPatch());
        EnablePatch(new EndingListBadgePatch());
        EnablePatch(new SyncStoryNotesPatch());
        EnablePatch(new SyncStoryNotesCallbackPatch()); // v3.6.0：收敛主挂点（ListQuests 前缀，防 JIT 内联绕过）
        EnablePatch(new SyncQuestStateChangePatch()); // v3.6.1：任务状态变更时收敛（进入交付事件增量，面板即时刷新）
        EnablePatch(new AsterQuest0ShopUnlockPatch()); // v3.7.0：0号任务完成 → Aster 商店全部解锁（按档案跳过任务锁剔除）
        EnablePatch(new Q65UnlockMapsPatch());
        EnablePatch(new AsterStockDisplayPatch());
        EnablePatch(new AsterStockTradePatch());
        EnablePatch(new AsterQuestItemKeepPatch()); // v2.59：任务物品死亡保留
        EnablePatch(new DialogPlaceholderPatch()); // 12.24：对话占位符 {玩家名}/{信物短名}
        EnablePatch(new AsterTokenHandoverPatch()); // 12.24：信物交付捕获
        EnablePatch(new AsterSellCapturePatch()); // v4.3.0：寄卖供货——捕获卖给 Aster 的物品
        EnablePatch(new AsterSupplyRoutePatch()); // v4.5.0：寄卖删除端点——/aster-supply/ 前缀放行
        EnablePatch(new AsterSupplyRemovePatch()); // v4.5.0：寄卖删除端点——/aster-supply/remove/<entryId> 应答
        EnablePatch(new EnsureAsterTraderInfoPatch()); // v4.8.0：profile 返回前补齐 Aster TradersInfo（原生可访问，替代客户端强制点亮）
        EnablePatch(new AsterInsuranceSessionPatch()); // v4.9.7：结算开始记录当前档案（整包掷骰读好感用）
        EnablePatch(new AsterInsuranceAllOrNothingPatch()); // v4.9.7：Aster 保险整包掷骰（命中整包全回保，未中整包不回）
        EnablePatch(new AsterInsuranceLabsPatch()); // v4.9.5：Aster 保险不受 Labs 全灭限制
        EnablePatch(new AsterInsuranceLabyrinthPatch()); // v4.9.5：Aster 保险不受 Labyrinth 全灭限制
        Detail("[Aster] Repair/insurance unlocked by default (gate removed).");

        sw.Stop();
        _logger.Info("[Aster] ═══ 载入摘要 ═══");
        _logger.Info($"[Aster] 配置   quests={_questConfig.Quests.Count} items={_questConfig.Items?.Count ?? 0} dialogs={_questConfig.Dialogs?.Count ?? 0} locales={string.Join("/", _localeFiles.Keys)}");
        _logger.Info($"[Aster] 商人   {(string)baseJson.Id} 货架={assortJson.Items.Count} 补货={resupplyMin}~{resupplyMax}s 保险={chance1}/{chance2}/{chance3}% 全解锁={(unlockAll ? "开" : "关")}");
        _logger.Info($"[Aster] 物品   新建={_nItems} 属性覆盖={_nEnforced} 刷点={_nSpawn} 寄卖黑名单={TraderAccess.BaseShopTpls.Count}");
        _logger.Info($"[Aster] 任务   新建={_nQuests} 配置套用={_nQuestCfg} 章节=2(8+4阶段)");
        _logger.Info($"[Aster] 对话   注册={_nDialogues}");
        _logger.Info($"[Aster] 补丁   已启用={_patchActive}（任何失败会单独打 ERROR）");
        _logger.Info($"[Aster] ═══ 载入完成 v4.10.7（{sw.ElapsedMilliseconds} ms）═══");
        return Task.CompletedTask;
    }

    // ---- 加载日志：v4.10.5 默认静默收集（计数进载入摘要），config.json 设 verboseLoadLog=true 时恢复逐条 Debug 输出 ----
    private int _nItems, _nEnforced, _nQuests, _nQuestCfg, _nDialogues, _nSpawn, _patchActive;
    private bool _verboseLoadLog;

    /// <summary>读取 mod 目录下可选 config.json（不存在/损坏走默认精简）</summary>
    private void LoadModConfig(string modFolder)
    {
        try
        {
            string cp = System.IO.Path.Combine(modFolder, "config.json");
            if (File.Exists(cp))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cp));
                if (doc.RootElement.TryGetProperty("verboseLoadLog", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True)
                    _verboseLoadLog = true;
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] config.json 解析失败（忽略，按默认精简日志）: " + ex.Message);
        }
    }

    private void Detail(string msg) { if (_verboseLoadLog) _logger.Debug(msg); }
    private void ItemCreated(string msg) { _nItems++; if (_verboseLoadLog) _logger.Debug(msg); }
    private void ItemEnforced(string msg) { _nEnforced++; if (_verboseLoadLog) _logger.Debug(msg); }
    private void QuestCreated(string msg) { _nQuests++; if (_verboseLoadLog) _logger.Debug(msg); }
    private void QuestConfigApplied(string msg) { _nQuestCfg++; if (_verboseLoadLog) _logger.Debug(msg); }
    private void DialogueRegistered(string msg) { _nDialogues++; if (_verboseLoadLog) _logger.Debug(msg); }
    private void SpawnInjected(string msg) { _nSpawn++; if (_verboseLoadLog) _logger.Debug(msg); }

    // 在本程序集内启用单个补丁，任何失败都写进 spt 日志（不静默）
    private void EnablePatch(AbstractPatch patch)
    {
        try
        {
            patch.Enable();
            _patchActive++;
            Detail("[Aster] Patch ACTIVE: " + patch.GetType().Name);
        }
        catch (Exception ex)
        {
            _logger.Error("[Aster] Patch FAILED: " + patch.GetType().Name + " -> " + ex.GetBaseException().Message);
        }
    }

    // v4.9.7：从 base.json 的 insurance 节点读取百分比（越界钳制 0-100，取整）
    private static int ReadChance(JsonElement ins, string name, int fallback)
    {
        if (!ins.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.Number)
        {
            return fallback;
        }

        double value = prop.GetDouble();
        if (value < 0)
        {
            value = 0;
        }
        else if (value > 100)
        {
            value = 100;
        }

        return (int)Math.Round(value);
    }

    // v2.48：items_config.json 的 props 覆盖——把用户配置的属性反射写到物品模板上。
    // 在所有物品创建完成之后调用；键名大小写不敏感，未识别的属性写警告并跳过。
    private void ApplyItemPropsOverrides()
    {
        if (_questConfig?.Items == null)
        {
            return;
        }
        var propMap = new Dictionary<string, System.Reflection.PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var pi in typeof(TemplateItemProperties).GetProperties())
        {
            propMap[pi.Name] = pi;
        }
        int itemsChanged = 0, propsApplied = 0;
        foreach (KeyValuePair<string, ItemLocalesConfig> kv in _questConfig.Items)
        {
            var props = kv.Value?.Props;
            if (props == null || props.Count == 0)
            {
                continue;
            }
            if (!_templateTable.Items.TryGetValue(new MongoId(kv.Key), out TemplateItem? tpl) || tpl.Properties == null)
            {
                _logger.Warning("[Aster] props 覆盖跳过（模板不存在）: " + kv.Key);
                continue;
            }
            foreach (KeyValuePair<string, System.Text.Json.JsonElement> pkv in props)
            {
                if (!propMap.TryGetValue(pkv.Key, out System.Reflection.PropertyInfo? pi))
                {
                    _logger.Warning("[Aster] props 未知属性（已跳过）: " + kv.Key + "." + pkv.Key);
                    continue;
                }
                try
                {
                    pi.SetValue(tpl.Properties, ConvertJsonElement(pi.PropertyType, pkv.Value));
                    propsApplied++;
                }
                catch (Exception ex)
                {
                    _logger.Warning("[Aster] props 赋值失败: " + kv.Key + "." + pkv.Key + " -> " + ex.Message);
                }
            }
            itemsChanged++;
        }
        _logger.Info("[Aster] Item props overrides applied: " + propsApplied + " props on " + itemsChanged + " items");
    }

    private static object? ConvertJsonElement(Type targetType, System.Text.Json.JsonElement el)
    {
        Type t = Nullable.GetUnderlyingType(targetType) ?? targetType;

        // Object → Dictionary<Enum, T>
        if (el.ValueKind == System.Text.Json.JsonValueKind.Object && t.IsGenericType
            && t.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            Type[] ga = t.GetGenericArguments();
            Type keyType = ga[0], valType = ga[1];
            var dict = (System.Collections.IDictionary)Activator.CreateInstance(t)!;
            foreach (var prop in el.EnumerateObject())
            {
                object key = keyType.IsEnum ? Enum.Parse(keyType, prop.Name) : prop.Name;
                object? val = ConvertJsonElement(valType, prop.Value);
                dict.Add(key, val);
            }
            return dict;
        }

        // Object → 普通类（用 JsonSerializer 反序列化）
        if (el.ValueKind == System.Text.Json.JsonValueKind.Object && !t.IsGenericType)
        {
            return System.Text.Json.JsonSerializer.Deserialize(el.GetRawText(), t);
        }

        // Array → List<string>
        if (el.ValueKind == System.Text.Json.JsonValueKind.Array && t == typeof(string))
        {
            // StimulatorBuffs 是 string，JSON 写成数组时取第一个
            foreach (var item in el.EnumerateArray()) return item.GetString();
            return "";
        }

        // v3.6.3：Array → 集合属性（如武器的 weapFireType 开火模式数组 ["single","fullauto"]）
        if (el.ValueKind == System.Text.Json.JsonValueKind.Array
            && (t == typeof(HashSet<string>) || t == typeof(List<string>) || t == typeof(string[])
                || (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>) && t.GetGenericArguments()[0] == typeof(string))))
        {
            var strs = new List<string>();
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    strs.Add(item.GetString()!);
                }
            }
            if (t == typeof(HashSet<string>)) return new HashSet<string>(strs);
            if (t == typeof(string[])) return strs.ToArray();
            return strs; // List<string> / IEnumerable<string>
        }

        if (el.ValueKind == System.Text.Json.JsonValueKind.Number)
        {
            if (t == typeof(double)) return el.GetDouble();
            if (t == typeof(float)) return (float)el.GetDouble();
            if (t == typeof(int)) return el.GetInt32();
            if (t == typeof(long)) return el.GetInt64();
            if (t == typeof(short)) return (short)el.GetInt32();
            if (t == typeof(ushort)) return (ushort)el.GetInt32();
            if (t == typeof(byte)) return (byte)el.GetInt32();
            if (t == typeof(sbyte)) return (sbyte)el.GetInt32();
            if (t == typeof(uint)) return (uint)el.GetInt64();
            if (t == typeof(ulong)) return el.GetUInt64();
            return el.GetDouble();
        }
        if (el.ValueKind == System.Text.Json.JsonValueKind.True)
        {
            return t == typeof(bool) ? true : t == typeof(object) ? true : throw new Exception("布尔值不能赋给 " + t.Name);
        }
        if (el.ValueKind == System.Text.Json.JsonValueKind.False)
        {
            return t == typeof(bool) ? false : t == typeof(object) ? false : throw new Exception("布尔值不能赋给 " + t.Name);
        }
        if (el.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            if (t == typeof(string)) return el.GetString();
            if (t == typeof(bool)) return bool.Parse(el.GetString()!);
            if (t == typeof(int)) return int.Parse(el.GetString()!);
            if (t == typeof(double)) return double.Parse(el.GetString()!);
            if (t.IsEnum) return Enum.Parse(t, el.GetString()!);
        }
        throw new Exception("无法将 " + el.ValueKind + " 转换为 " + t.Name);
    }

    // Aster 专属物品加入跳蚤市场自定义黑名单：任何服务器配置下都不会在市场出售/刷出
    private void EnforceAsterRagfairBlacklist()
    {
        string[] exclusive =
        {
            AsterIbuprofenTpl,
            AsterBloodTpl,
            BalletPosterTpl,
            AsterNecklaceTpl,
            AsterCombatStimTpl,
            AsterRestoreStimTpl,
            Aster50CalTpl,
            AsterCultAmuletTpl,
            AsterCultAmulet2Tpl,
            AsterReserveCultAmuletTpl,
            AsterReserveCultAmulet2Tpl,
            AsterRitualAmuletTpl,
            AsterPropranololTpl,
            AsterStreetPropranololTpl,
            MessengerLetterTpl,
            AsterDeagleMag14Tpl,
            AsterDeagleAmmoTpl,
            IrinaNecklaceTpl,
            AsterToffeeTpl // 太妃糖：禁止跳蚤市场出售
        };
        foreach (string id in exclusive)
        {
            _ragfairConfig.Dynamic.Blacklist.Custom.Add(new MongoId(id));
        }
        Detail("[Aster] Added " + exclusive.Length + " exclusive items to ragfair custom blacklist.");
    }

    // ==================== 药品效果 ====================

    // v3.1：从 data/buff_config.json 读取 buff 数值并注册
    private void LoadBuffsFromJson(string modFolder)
    {
        try
        {
            string path = IoPath.Combine(modFolder, "data", "buff_config.json");
            if (!File.Exists(path))
            {
                _logger.Warning("[Aster] buff_config.json not found, using code defaults");
                RegisterAsterBuff();
                RegisterAsterCombatBuff();
                RegisterAsterPureBuff();
                RegisterAsterRestoreBuff();
                return;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            int registered = 0;
            foreach (var buffGroup in root.EnumerateObject())
            {
                if (buffGroup.Name.StartsWith("_")) continue;
                string buffId = buffGroup.Name;
                var buffs = new List<StimulatorBuff>();
                if (buffGroup.Value.TryGetProperty("buffs", out var buffsEl))
                {
                    foreach (var b in buffsEl.EnumerateArray())
                    {
                        buffs.Add(new StimulatorBuff
                        {
                            BuffType = b.GetProperty("buffType").GetString() ?? "",
                            Value = b.TryGetProperty("value", out var v) ? v.GetDouble() : 0,
                            Duration = b.TryGetProperty("duration", out var d) ? d.GetDouble() : 0,
                            Delay = b.TryGetProperty("delay", out var dl) ? dl.GetDouble() : 0,
                            Chance = b.TryGetProperty("chance", out var c) ? c.GetDouble() : 1.0,
                            AbsoluteValue = b.TryGetProperty("absoluteValue", out var a) && a.GetBoolean(),
                            SkillName = b.TryGetProperty("skillName", out var sn) ? sn.GetString() ?? "" : ""
                        });
                    }
                }
                if (buffGroup.Value.TryGetProperty("skillBuffs", out var skillEl))
                {
                    foreach (var s in skillEl.EnumerateArray())
                    {
                        buffs.Add(new StimulatorBuff
                        {
                            BuffType = "SkillRate",
                            SkillName = s.GetProperty("skillName").GetString() ?? "",
                            Value = s.TryGetProperty("value", out var v) ? v.GetDouble() : 0,
                            Duration = s.TryGetProperty("duration", out var d) ? d.GetDouble() : 0,
                            Delay = s.TryGetProperty("delay", out var dl) ? dl.GetDouble() : 0,
                            Chance = 1.0,
                            AbsoluteValue = true
                        });
                    }
                }
                _globalTable.Configuration.Health.Effects.Stimulator.Buffs[buffId] = buffs;
                registered++;
                Detail("[Aster] Registered buff from JSON: " + buffId + " (" + buffs.Count + " effects)");
            }
            _logger.Info("[Aster] LoadBuffsFromJson: registered " + registered + " buff groups");
        }
        catch (Exception ex)
        {
            _logger.Error("[Aster] LoadBuffsFromJson failed: " + ex);
            RegisterAsterBuff();
            RegisterAsterCombatBuff();
            RegisterAsterPureBuff();
            RegisterAsterRestoreBuff();
        }
    }

    private void RegisterAsterBuff()
    {
        try
        {
            _globalTable.Configuration.Health.Effects.Stimulator.Buffs[BuffsAsterBlood] = new List<StimulatorBuff>
            {
                new StimulatorBuff
                {
                    AbsoluteValue = true,
                    BuffType = "HealthRate",
                    Chance = 1.0,
                    Delay = 1.0,
                    Duration = 150.0,
                    SkillName = "",
                    Value = 6.0
                },
                // v4.9.16：止血 + 预防出血——对齐原版 Buffs_Perfotoran（delay 1 / duration 60）
                new StimulatorBuff
                {
                    AbsoluteValue = true,
                    BuffType = "RemoveAllBloodLosses",
                    Chance = 1.0,
                    Delay = 1.0,
                    Duration = 60.0,
                    SkillName = "",
                    Value = 0.0
                },
                new StimulatorBuff
                {
                    AbsoluteValue = true,
                    BuffType = "Antidote",
                    Chance = 1.0,
                    Delay = 1.0,
                    Duration = 60.0,
                    SkillName = "",
                    Value = 0.0
                }
            };
            Detail("[Aster] Registered stimulator buff: Buffs_AsterBlood (HealthRate +6 HP/s 150 s, RemoveAllBloodLosses 60 s, Antidote 60 s)");
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] Failed to register stimulator buff Buffs_AsterBlood: " + ex.Message);
        }
    }

    // v4.9.16：复原针剂 buff（buff_config.json 缺失时的代码兜底）
    private void RegisterAsterRestoreBuff()
    {
        try
        {
            _globalTable.Configuration.Health.Effects.Stimulator.Buffs[BuffsAsterRestore] = new List<StimulatorBuff>
            {
                new StimulatorBuff
                {
                    AbsoluteValue = true,
                    BuffType = "StaminaRate",
                    Chance = 1.0,
                    Delay = 1.0,
                    Duration = 2.0,
                    SkillName = "",
                    Value = 400.0
                },
                new StimulatorBuff
                {
                    AbsoluteValue = true,
                    BuffType = "HealthRate",
                    Chance = 1.0,
                    Delay = 1.0,
                    Duration = 2.0,
                    SkillName = "",
                    Value = 400.0
                }
            };
            Detail("[Aster] Registered stimulator buff: Buffs_AsterRestore (StaminaRate/HealthRate +400, 2 s)");
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] Failed to register stimulator buff Buffs_AsterRestore: " + ex.Message);
        }
    }

    // ==================== 物品创建 ====================

    private void CreateAsterIbuprofen()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(IbuprofenTpl),
            NewId = new MongoId(AsterIbuprofenTpl),
            ParentId = new MongoId(MedicalParentId),
            NewItemName = "item_meds_ibuprofen_aster",
            OverrideProperties = new TemplateItemProperties
            {
                EffectsDamage = new Dictionary<DamageEffectType, EffectsDamageProperties>
                {
                    [(DamageEffectType)7] = new EffectsDamageProperties
                    {
                        Value = 0.0,
                        Delay = 0.0,
                        Duration = 1200.0,
                        FadeOut = 10.0
                    }
                },
                EffectsHealth = new Dictionary<HealthFactor, EffectsHealthProperties>
                {
                    // v3.5.4：水分/能量回复按更新计划从 60/60 降为 30/30
                    [(HealthFactor)3] = new EffectsHealthProperties { Value = 30.0 },
                    [(HealthFactor)2] = new EffectsHealthProperties { Value = 30.0 }
                },
                MaxHpResource = 8,
                MaximumNumberOfUsage = 8,
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterIbuprofenTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "Aster 的特制布洛芬",
                    ShortName = "Aster 布洛芬",
                    Description = "经过改良的布洛芬药物，是甜的。"
                },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Ibuprofen creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        ItemCreated("[Aster] Ibuprofen created: " + (string)result.ItemId);
        FixClobberedProps(IbuprofenTpl, AsterIbuprofenTpl);
    }

    // q21 普萘洛尔特效药：布洛芬基底，仅在森林锯木厂刷一次，不进商店/市场/随机战利品
    private void CreateAsterPropranolol()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(OloloVitaminsTpl),
            NewId = new MongoId(AsterPropranololTpl),
            ParentId = new MongoId(MedicalSuppliesParentId),
            NewItemName = "item_meds_propranolol_aster",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterPropranololTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "普萘洛尔特效药",
                    ShortName = "普萘洛尔",
                    Description = "一瓶你不知道是什么的药物。"
                },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Propranolol creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        ItemCreated("[Aster] Propranolol created: " + (string)result.ItemId);
        FixClobberedProps(OloloVitaminsTpl, AsterPropranololTpl);
        EnforceQuestItemProps(AsterPropranololTpl, "propranolol");
    }

    // q25 街区药店普萘洛尔：独立模板，避免与 q21 森林普萘洛尔共用模板串任务
    private void CreateAsterStreetPropranolol()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(OloloVitaminsTpl),
            NewId = new MongoId(AsterStreetPropranololTpl),
            ParentId = new MongoId(MedicalSuppliesParentId),
            NewItemName = "item_meds_propranolol_aster_streets",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterStreetPropranololTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "普萘洛尔特效药",
                    ShortName = "普萘洛尔",
                    Description = "一瓶你不知道是什么的药物。"
                },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Street propranolol creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        ItemCreated("[Aster] Street propranolol created: " + (string)result.ItemId);
        FixClobberedProps(OloloVitaminsTpl, AsterStreetPropranololTpl);
        EnforceQuestItemProps(AsterStreetPropranololTpl, "street propranolol");
    }

    // q25 强效镇静剂：吗啡基底（注射器外观），仅在街区药店2强制刷新一次，不进商店/市场/随机战利品
    private void CreateAsterSedative()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(DisposableSyringeTpl),
            NewId = new MongoId(AsterSedativeTpl),
            ParentId = new MongoId(MedicalSuppliesParentId),
            NewItemName = "item_meds_sedative_aster",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterSedativeTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "强效镇静剂",
                    ShortName = "镇静剂",
                    Description = "一根蓝色的镇静剂。"
                },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Sedative creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        ItemCreated("[Aster] Sedative created: " + (string)result.ItemId);
        FixClobberedProps(DisposableSyringeTpl, AsterSedativeTpl);
        EnforceQuestItemProps(AsterSedativeTpl, "sedative");
    }

    // q25 曲唑酮特效药：布洛芬基底（药瓶外观），仅在街区药店3强制刷新一次，不进商店/市场/随机战利品
    private void CreateAsterTrazodone()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(OloloVitaminsTpl),
            NewId = new MongoId(AsterTrazodoneTpl),
            ParentId = new MongoId(MedicalSuppliesParentId),
            NewItemName = "item_meds_trazodone_aster",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterTrazodoneTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "曲唑酮特效药",
                    ShortName = "曲唑酮",
                    Description = "一瓶你不知道是什么的药物。"
                },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Trazodone creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        ItemCreated("[Aster] Trazodone created: " + (string)result.ItemId);
        FixClobberedProps(OloloVitaminsTpl, AsterTrazodoneTpl);
        EnforceQuestItemProps(AsterTrazodoneTpl, "trazodone");
    }

    // ==================== v2.20 新物品：排异血清 / 迷宫卡 / 实验员笔记 / 空白卡 / 特殊注射器 / 生物识别卡 ====================
    private const string HemostaticTpl = "5e8488fa988a8701445df1e4";
    private const string SalineBottleBaseTpl = "59e3606886f77417674759a5"; // Saline solution 盐水瓶（nacl），零号溶剂基底
    private const string HemostaticParentId = "5448f3ac4bdc2dce718b4569";
    private const string KeycardParentId = "5c164d2286f774194c5e69fa";
    private const string LabCardBaseTpl = "679b9819a2f2dd4da9023512";
    private const string BlankRfidBaseTpl = "67c031b79320f644db06f456";
    private const string WhiteCardBaseTpl = "5c1d0efb86f7744baf2e7b7b"; // v3.4：生物识别钥匙卡基底改为红卡（item_keycard_lab_red），原白卡为橙色外观

    // 1) 排异血清：止血剂基底，止血 + 移骨折 + 修复坏死，MaxHpResource 1200，普通可使用物品
    private void CreateAsterRejectionSerum()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(HemostaticTpl),
            NewId = new MongoId(AsterRejectionSerumTpl),
            ParentId = new MongoId(HemostaticParentId),
            NewItemName = "item_meds_rejection_serum_aster",
            OverrideProperties = new TemplateItemProperties
            {
                MaxHpResource = 1200,
                HpResourceRate = 150.0,
                MedEffectType = "duringUse",
                QuestItem = false,
                CanSellOnRagfair = false,
                EffectsDamage = new Dictionary<DamageEffectType, EffectsDamageProperties>
                {
                    [DamageEffectType.HeavyBleeding] = new EffectsDamageProperties { Delay = 0.0, Duration = 0.0, FadeOut = 0.0 },
                    [DamageEffectType.LightBleeding] = new EffectsDamageProperties { Delay = 0.0, Duration = 0.0, FadeOut = 0.0 },
                    [DamageEffectType.Fracture] = new EffectsDamageProperties { Delay = 0.0, Duration = 0.0, FadeOut = 0.0 },
                    [DamageEffectType.DestroyedPart] = new EffectsDamageProperties { Delay = 0.0, Duration = 0.0, FadeOut = 0.0, HealthPenaltyMin = 25.0, HealthPenaltyMax = 45.0 }
                }
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterRejectionSerumTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "Aster的排异血清", ShortName = "排异血清",
                    Description = "使用起来的感觉非常奇怪，最好不要多想你体内发生了什么。" },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Rejection serum creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        FixClobberedProps(HemostaticTpl, AsterRejectionSerumTpl);
        ItemCreated("[Aster] Rejection serum created: " + (string) result.ItemId);
    }
    private void CreateAsterResearcherNote()
    {
        CreateReadableStoryItem(SpyNetNoteBaseTpl, AsterResearcherNoteTpl, "item_info_note_aster_researcher",
            new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "实验员的笔记", ShortName = "笔记",
                    Description = "泰拉集团实验员的笔记。然而，这份笔记的存在，却恰恰证明了这个实验员的大火并没有烧尽一切。" },
            }, "researcher note");
        // base 模板(spynet)是单页 prefab，客户端不显示翻页；换成支持 9 页的多页模板，才能显示 Page1~Page6
        if (_templateTable.Items.TryGetValue(new MongoId(AsterResearcherNoteTpl), out TemplateItem? item) && item.Properties != null)
        {
            item.Properties.NoteTemplatePrefab = "note_research_labyrinth_template";
            Detail("[Aster] Researcher note prefab switched to multi-page: note_quest_book_of_coming_template");
        }
    }

    // 4) 空白的卡片：q30 目标，QuestItem
    private void CreateAsterBlankCard()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(BlankRfidBaseTpl),
            NewId = new MongoId(AsterBlankCardTpl),
            ParentId = new MongoId(KeycardParentId),
            NewItemName = "item_keycard_blank_aster",
            OverrideProperties = new TemplateItemProperties
            {
                MaximumNumberOfUsage = 0,
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterBlankCardTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "空白的卡片", ShortName = "空白卡片", Description = "一张空白的卡片。" },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Blank card creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        FixClobberedProps(BlankRfidBaseTpl, AsterBlankCardTpl);
        EnforceQuestItemProps(AsterBlankCardTpl, "blank card");
    }

    // 5) 特殊注射器：q30 目标，一次性注射器基底（不可使用），QuestItem
    private void CreateAsterSpecialSyringe()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(DisposableSyringeTpl),
            NewId = new MongoId(AsterSpecialSyringeTpl),
            ParentId = new MongoId(MedicalSuppliesParentId),
            NewItemName = "item_syringe_special_aster",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterSpecialSyringeTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "特殊注射器", ShortName = "注射器",
                    Description = "看起来和普通的注射器没有什么区别。" },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Special syringe creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        FixClobberedProps(DisposableSyringeTpl, AsterSpecialSyringeTpl);
        EnforceQuestItemProps(AsterSpecialSyringeTpl, "special syringe");
    }

    // 6) 生物识别钥匙卡：白卡基底，无限，普通物品（商店），开所有钥匙卡锁
    private void CreateAsterBiometricKeycard()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(WhiteCardBaseTpl),
            NewId = new MongoId(AsterBiometricKeycardTpl),
            ParentId = new MongoId(KeycardParentId),
            NewItemName = "item_keycard_biometric_aster",
            OverrideProperties = new TemplateItemProperties
            {
                MaximumNumberOfUsage = 7,
                QuestItem = false,
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterBiometricKeycardTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "生物识别钥匙卡", ShortName = "生物识别卡",
                    Description = "Aster交给你的特殊钥匙卡，拥有着最高权限的通行证。" },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Biometric keycard creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        FixClobberedProps(WhiteCardBaseTpl, AsterBiometricKeycardTpl);
        if (_templateTable.Items.TryGetValue(new MongoId(AsterBiometricKeycardTpl), out TemplateItem? bi) && bi.Properties != null)
        {
            bi.Properties.MaximumNumberOfUsage = 7;
            bi.Properties.QuestItem = false;
            bi.Properties.CanSellOnRagfair = false;
            // v4.9.3：指向自定义贴图 bundle（此前从未设置，游戏里一直显示原版红卡贴图）
            bi.Properties.Prefab.Path = "aster_biometric_card.bundle";
        }
        ItemCreated("[Aster] Biometric keycard created: " + (string) result.ItemId + " (prefab aster_biometric_card.bundle)");
    }

    // 7) 零号溶剂：q31 目标，盐水瓶（nacl）基底，QuestItem，实验室固定坐标投放
    private void CreateAsterSalineSolution()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(SalineBottleBaseTpl),
            NewId = new MongoId(AsterSalineSolutionTpl),
            ParentId = new MongoId(MedicalSuppliesParentId),
            NewItemName = "item_barter_saline_zero_aster",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterSalineSolutionTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "零号溶剂", ShortName = "零号溶剂",
                    Description = "你并不清楚它到底是做什么的。" },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Zero solvent creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        FixClobberedProps(SalineBottleBaseTpl, AsterSalineSolutionTpl);
        EnforceQuestItemProps(AsterSalineSolutionTpl, "zero solvent");
        ItemCreated("[Aster] Zero solvent created: " + (string) result.ItemId);
    }

    // 太妃糖：原版白糖（item_food_sugar）基底，属性同原版糖；无货值（手册价 150），
    // 不可上跳蚤、不可卖给其他商人，只能卖给 Leaf 商店；刷新复用原版白糖的食物散落点与权重。
    private const string SugarBaseTpl = "59e3577886f774176a362503"; // 原版一包糖
    private const string SugarParentId = "5448e8d04bdc2ddf718b4569"; // Food

    private void CreateAsterToffee()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(SugarBaseTpl),
            NewId = new MongoId(AsterToffeeTpl),
            ParentId = new MongoId(SugarParentId),
            NewItemName = "item_food_toffee_aster",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterToffeeTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "太妃糖", ShortName = "太妃糖",
                    Description = "一盒板板正正的太妃糖，无论谁收到它都会开心很久吧。" },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Toffee creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        FixClobberedProps(SugarBaseTpl, AsterToffeeTpl);
        if (_templateTable.Items.TryGetValue(new MongoId(AsterToffeeTpl), out TemplateItem? tf) && tf.Properties != null)
        {
            tf.Properties.CanSellOnRagfair = false;
            tf.Properties.Prefab.Path = "aster_toffee.bundle";
            // 使用模型（手持/吃喝动画容器 prefab）：基于原版 item_food_sugar_container.bundle 重打包的 aster_toffee_use.bundle，
            // 自带材质 item_food_sugar_LOD0 的贴图引用已指向 aster_toffee_textures.bundle（太妃糖贴图），动画/音效沿用原版
            tf.Properties.UsePrefab.Path = "aster_toffee_use.bundle";
        }
        ItemCreated("[Aster] Toffee created: " + (string) result.ItemId + " (prefab aster_toffee.bundle, useprefab aster_toffee_use.bundle)");
    }

    /// <summary>
    /// 万能钥匙卡（生物识别卡）作为所有地图的通行证：
    /// 1) 把卡 id 加入 Base.AccessKeys / AccessKeysPvE（去重）；
    /// 2) 客户端菜单/战局中转点真正校验的是 Base.access（menu_PVE/PVP + transit_PVE/PVP），
    ///    把其中有门票要求的地图的 access 条目整体替换为生物识别卡（保留原数量要求）。
    /// 覆盖实验室、迷宫、破冰船等所有要求门票的地图。
    /// </summary>
    private void GrantUniversalMapAccess()
    {
        try
        {
            int granted = 0;
            int accessMaps = 0;
            foreach (var prop in typeof(LocationTable).GetProperties())
            {
                if (prop.PropertyType != typeof(Location)) continue;
                if (prop.GetValue(_locationTable) is not Location loc || loc.Base == null) continue;

                var keys = (loc.Base.AccessKeys ?? Enumerable.Empty<string>()).ToList();
                var keysPve = (loc.Base.AccessKeysPvE ?? Enumerable.Empty<string>()).ToList();
                bool changed = false;
                if (!keys.Contains(AsterBiometricKeycardTpl)) { keys.Add(AsterBiometricKeycardTpl); changed = true; }
                if (!keysPve.Contains(AsterBiometricKeycardTpl)) { keysPve.Add(AsterBiometricKeycardTpl); changed = true; }
                if (changed)
                {
                    loc.Base.AccessKeys = keys;
                    loc.Base.AccessKeysPvE = keysPve;
                    granted++;
                }

                // access 字段：客户端选图菜单与 transit 中转点按此校验背包里的门票。
                // 客户端 LocationAccessRequirementsUtility.HasAnyValidAccessRequirement /
                // TryFindSatisfiedRequirement 为「任一条目满足即可」语义，因此这里叠加
                // （不替换）生物识别卡条目：原门票照常可用，生物卡也能进。
                var access = loc.Base.Access;
                if (access == null) continue;
                bool accessChanged = false;
                foreach (var dict in new[] { access.MenuPvP, access.MenuPvE, access.TransitPvP, access.TransitPvE })
                {
                    if (dict == null || dict.Count == 0) continue;
                    if (dict.ContainsKey(AsterBiometricKeycardTpl)) continue;
                    dict[AsterBiometricKeycardTpl] = new AccessRequirement { Count = 1 };
                    accessChanged = true;
                    Detail($"[Aster] {prop.Name} access 叠加生物识别卡门票（原门票保留）");
                }
                if (accessChanged) accessMaps++;
            }
            Detail("[Aster] 生物识别卡已加入 " + granted + " 张地图的 AccessKeys，并替换 " + accessMaps + " 张地图的 access 门票要求（含实验室/迷宫/破冰船）。");
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] GrantUniversalMapAccess 失败: " + ex);
        }
    }

    private void CreateAsterBlood()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(PerfotoranTpl),
            NewId = new MongoId(AsterBloodTpl),
            ParentId = new MongoId(StimulatorParentId),
            NewItemName = "item_stimulator_perfotoran_aster",
            OverrideProperties = new TemplateItemProperties
            {
                StimulatorBuffs = BuffsAsterBlood,
                EffectsDamage = new Dictionary<DamageEffectType, EffectsDamageProperties>
                {
                    // v4.9.16：逐字段对齐 Perfotoran 原版——原版这些条目只有 delay/duration/fadeOut，
                    // 不带 value；多写 value=0 会让客户端不按“治疗/预防出血”处理（实测不止血），故移除
                    [(DamageEffectType)0] = new EffectsDamageProperties { Delay = 0.0, Duration = 60.0, FadeOut = 0.0 },
                    [(DamageEffectType)1] = new EffectsDamageProperties { Delay = 0.0, Duration = 60.0, FadeOut = 0.0 },
                    [(DamageEffectType)4] = new EffectsDamageProperties { Delay = 0.0, Duration = 60.0, FadeOut = 0.0 },
                    [(DamageEffectType)6] = new EffectsDamageProperties { Delay = 0.0, Duration = 60.0, FadeOut = 0.0 }
                },
                MaxHpResource = 6,
                MaximumNumberOfUsage = 6,
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterBloodTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "Aster 的人造血",
                    ShortName = "Aster 人造血",
                    Description = "强效的针剂，注入之后，会持续修复身体的损伤，每次你问起它的来源，Aster总是会支支吾吾的。"
                },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Artificial blood creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        ItemCreated("[Aster] Artificial blood created: " + (string)result.ItemId);
        FixClobberedProps(PerfotoranTpl, AsterBloodTpl);
    }

    private void CreateBalletPoster()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(AlexGreenPosterTpl),
            NewId = new MongoId(BalletPosterTpl),
            ParentId = new MongoId(FlyerParentId),
            NewItemName = "item_poster_ballet_aster",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(BalletPosterTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "芭蕾舞者的海报",
                    ShortName = "芭蕾海报",
                    Description = "只是一张海报而已。"
                },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Ballet poster creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        ItemCreated("[Aster] Ballet poster created: " + (string)result.ItemId);
        FixClobberedProps(AlexGreenPosterTpl, BalletPosterTpl);
    }

    private void CreateAsterNecklace()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(ProkillNecklaceTpl),
            NewId = new MongoId(AsterNecklaceTpl),
            ParentId = new MongoId(JewelryParentId),
            NewItemName = "item_barter_valuable_necklace_aster",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterNecklaceTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "Aster 的贴身项链",
                    ShortName = "Aster 项链",
                    Description = "Aster曾经一直戴在身上的项链，岁月在这根项链身上留下了痕迹，但很显然，原主人一直非常用心的保留着它。"
                },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Necklace creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        ItemCreated("[Aster] Necklace created: " + (string)result.ItemId);
        FixClobberedProps(ProkillNecklaceTpl, AsterNecklaceTpl);
    }

    private void CreateAsterClue()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(QuestAmuletTpl),
            NewId = new MongoId(AsterClueTpl),
            ParentId = new MongoId(InfoItemRootId),
            NewItemName = "item_quest_aster_clue",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterClueTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "Aster 的线索",
                    ShortName = "线索",
                    Description = "在海关宿舍楼 314 房间找到的神秘护身符，上面刻着陌生的邪教符号，Aster 或许知道它的含义。"
                },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Clue item creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        ItemCreated("[Aster] Clue item created: " + (string)result.ItemId);
        FixClobberedProps(QuestAmuletTpl, AsterClueTpl);
    }

    private void EnforceClueProps()
    {
        if (_templateTable.Items.TryGetValue(new MongoId(AsterClueTpl), out TemplateItem? item) && item.Properties != null)
        {
            item.Properties.QuestItem = true;
            item.Properties.CanSellOnRagfair = false;
            item.Properties.DiscardLimit = -1.0;
            ItemEnforced("[Aster] Enforced clue props: QuestItem=true, CanSellOnRagfair=false, DiscardLimit=-1");
        }
        else
        {
            _logger.Warning("[Aster] Cannot enforce clue props: template not found: " + AsterClueTpl);
        }
    }

    // ==================== 314 房刷点注入（官方 LazyLoad.AddTransformer）====================

    private void InjectAsterClueSpawns()
    {
        try
        {
            var bigmapLoot = _locationTable.Bigmap?.LooseLoot;
            if (bigmapLoot == null)
            {
                _logger.Warning("[Aster] Cannot inject clue spawns: bigmap LooseLoot is null");
                return;
            }

            bigmapLoot.AddTransformer(looseLoot =>
            {
                if (looseLoot?.SpawnpointsForced == null)
                {
                    return looseLoot;
                }

                List<Spawnpoint> list = new List<Spawnpoint>(looseLoot.SpawnpointsForced);
                List<Spawnpoint> originals = list.Where(sp => sp.Template?.Items != null &&
                    sp.Template.Items.Any(i => i.Template == new MongoId(QuestAmuletTpl))).ToList();

                int added = 0;
                foreach (Spawnpoint orig in originals.Take(1))
                {
                    if (orig.Template == null)
                    {
                        continue;
                    }

                    SpawnpointTemplate newTpl = orig.Template with
                    {
                        Id = orig.Template.Id + "_aster_clue_" + added,
                        Items = new List<SptLootItem>
                        {
                            new SptLootItem
                            {
                                Id = new MongoId(),
                                Template = new MongoId(AsterClueTpl)
                            }
                        }
                    };
                    list.Add(orig with { Template = newTpl });
                    added++;
                }

                looseLoot.SpawnpointsForced = list;
                SpawnInjected("[Aster] Injected " + added + " Aster clue spawnpoints into Customs 314 room (original amulet spawnpoints preserved)");
                return looseLoot;
            });
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] Failed to inject clue spawnpoints: " + ex.Message);
        }
    }

    // ==================== q10 专属鹦鹉（克隆原版 Axel 鹦鹉，仅在 Concordia 64 房刷）====================

    private void CreateAsterParrot()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(NativeParrotTpl),
            NewId = new MongoId(AsterParrotTpl),
            ParentId = new MongoId(JewelryParentId),
            NewItemName = "item_quest_aster_parrot",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterParrotTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "Aster 的鹦鹉",
                    ShortName = "鹦鹉",
                    Description = "在 Concordia 64 号公寓锁着的房间里找到的 Axel 鹦鹉雕像，Aster 对它格外珍视。"
                },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Parrot item creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        ItemCreated("[Aster] Parrot item created: " + (string)result.ItemId);
        FixClobberedProps(NativeParrotTpl, AsterParrotTpl);
    }

    private void EnforceParrotProps()
    {
        if (_templateTable.Items.TryGetValue(new MongoId(AsterParrotTpl), out TemplateItem? item) && item.Properties != null)
        {
            item.Properties.QuestItem = true;
            item.Properties.CanSellOnRagfair = false;
            item.Properties.DiscardLimit = -1.0;
            ItemEnforced("[Aster] Enforced parrot props: QuestItem=true, CanSellOnRagfair=false, DiscardLimit=-1");
        }
        else
        {
            _logger.Warning("[Aster] Cannot enforce parrot props: template not found: " + AsterParrotTpl);
        }
    }

    // ==================== 可阅读笔记（信息任务载体，Notes 父类）====================
    private void CreateAsterResearchFile()
    {
        CreateReadableStoryItem(ResearchFileBaseTpl, AsterResearchFileTpl, "item_info_note_aster_research",
            new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "泰拉集团的研究文件", ShortName = "研究文件",
                    Description = "里面夹着一张老旧的照片，上面是泰拉集团工作人员的合影。在里面有一个突兀的身影，她穿着白色的泰拉集团制服，但相比其他人矮了一大截，很显然是一个年龄不大的小女孩。" },
            }, "泰拉集团研究文件");
    }

    private void CreateAsterCultNote()
    {
        CreateReadableStoryItem(SpyNetNoteBaseTpl, AsterCultNoteTpl, "item_info_note_aster_sect",
            new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "邪教徒的笔记", ShortName = "笔记",
                    Description = "在笔记的夹层里有着一张照片，看上去像是监控探头捕捉到的画面，画面是像素极低的黑白，内容也相当诡异，仿佛有一个小小的身影正站在有无数残破躯块的尸山血海里，正在回头看向镜头。" },
            }, "邪教徒笔记");
    }

    private void CreateReadableStoryItem(string cloneTpl, string newTpl, string newName, Dictionary<string, LocaleDetails> locales, string label)
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(cloneTpl),
            NewId = new MongoId(newTpl),
            ParentId = new MongoId(NotesParentId),
            NewItemName = newName,
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false,
                QuestItem = true,
                DiscardLimit = -1.0
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(newTpl, locales)
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Readable story item failed (" + label + "): " + string.Join("; ", result.Errors));
            return;
        }
        FixClobberedProps(cloneTpl, newTpl);
        EnforceReadableStoryProps(newTpl);
        AddNotePagesForTpl(newTpl);
        ItemCreated("[Aster] Readable story item created (" + label + "): " + newTpl);
    }

    // 解除克隆基底自带的原版任务绑定，保留其阅读纸张模板（personalfile / sectantPriest），成为可自由阅读的独立物品
    private void EnforceReadableStoryProps(string tpl)
    {
        if (_templateTable.Items.TryGetValue(new MongoId(tpl), out TemplateItem? item) && item.Properties != null)
        {
            item.Properties.QuestConditions = new List<QuestStatusCondition>();
            item.Properties.CompletableConditions = new List<CompletableCondition>();
            item.Properties.QuestItem = true;
            item.Properties.CanSellOnRagfair = false;
            item.Properties.DiscardLimit = -1.0;
            item.Properties.AllowBear = true;
            item.Properties.AllowUsec = true;
            item.Properties.AllowSavage = false;
        }
        else
        {
            _logger.Warning("[Aster] Cannot enforce readable story props: " + tpl);
        }
    }

    // 为指定可阅读物品写入多页正文（config items.<tpl>.<lang>.notePage1..notePage6，写入 <tpl>_Note_Page{N}_Text1）
    private void AddNotePagesForTpl(string tpl)
    {
        foreach (string lang in new[] { "ch", "en", "ru", "jp" })
        {
            string langCapture = lang;
            List<string> pages = GetItemNotePages(tpl, lang);
            // v4.2.3：data/locales/<lang>.json 的 NotePage1..N 按页序覆盖；
            // 配置里该语言没有笔记页（如 items_quest.json 只写了 ch）时，直接采用语言文件的页序
            AsterLocaleFile? lf = GetLocaleFile(lang);
            if (lf?.Items != null && lf.Items.TryGetValue(tpl, out ItemLocaleOverride? ov))
            {
                string?[] filePages = { ov.NotePage1, ov.NotePage2, ov.NotePage3, ov.NotePage4, ov.NotePage5, ov.NotePage6 };
                if (pages.Count == 0)
                {
                    foreach (string? fp in filePages)
                    {
                        if (!string.IsNullOrWhiteSpace(fp))
                        {
                            pages.Add(BuildNotePageText(fp, tpl));
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < pages.Count && i < filePages.Length; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(filePages[i]))
                        {
                            pages[i] = BuildNotePageText(filePages[i], tpl);
                        }
                    }
                }
            }
            TraderAccess.Logger?.Info("[Aster] NotePages " + tpl + " [" + lang + "] = " + pages.Count + " 页");
            if (_localeTable.Global.TryGetValue(langCapture, out LazyLoad<GlobalLocaleDictionary>? lazy) && lazy != null)
            {
                string tplCapture = tpl;
                List<string> pagesCapture = pages;
                lazy.AddTransformer(dict =>
                {
                    if (dict != null)
                    {
                        for (int i = 0; i < pagesCapture.Count; i++)
                        {
                            dict[tplCapture + "_Note_Page" + (i + 1) + "_Text1"] = pagesCapture[i];
                        }
                    }
                    return dict;
                });
            }
            else
            {
                _logger.Warning("[Aster] Cannot add note page locale for " + tpl + ": " + langCapture);
            }
        }
    }

    // v3.5.9：q14 任务物品由 Ferro 胸挂（Rig 模板，拾取/完成链路不可靠且曾不刷）改为
    // Granit 4RS 6 级防弹插板（黑色军团）——普通物品类，与其他能正常完成的任务物品同构。
    // tpl 保持 65a…116 不变，所有引用（FindItem/刷点/黑名单/死亡保留）零改动。
    private void CreateAsterArmorPlate()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(Granit4RSPlateTpl),
            NewId = new MongoId(AsterArmorPlateTpl),
            ParentId = new MongoId(ArmorPlateParentId),
            NewItemName = "item_quest_aster_granitplate",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false,
                QuestItem = true,
                DiscardLimit = -1.0
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterArmorPlateTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "Granit 4RS 防弹插板（黑色军团）", ShortName = "防弹插板",
                    Description = "被大口径子弹贯穿的 6 级防弹插板，已经完全不能用了。" },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Ferro rig creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        FixClobberedProps(Granit4RSPlateTpl, AsterArmorPlateTpl);
        EnforcePlateProps();
        ItemCreated("[Aster] Granit plate created: " + (string)result.ItemId);
    }

    // v3.5.9：插板为普通物品类，仅需任务物品化（不再有 Rig 的网格/布局处理）
    private void EnforcePlateProps()
    {
        if (_templateTable.Items.TryGetValue(new MongoId(AsterArmorPlateTpl), out TemplateItem? item) && item.Properties != null)
        {
            item.Properties.QuestItem = true;
            item.Properties.CanSellOnRagfair = false;
            item.Properties.DiscardLimit = -1.0;
            ItemEnforced("[Aster] Enforced plate props: QuestItem=true, CanSellOnRagfair=false");
        }
        else
        {
            _logger.Warning("[Aster] Cannot enforce ferro rig props: " + AsterArmorPlateTpl);
        }
    }

    // 一张整洁的老旧字条：伊琳娜托付给 Aster 的信物话语（复用 Aster 笔记同款纸张），暂不绑定任务/刷点
    private void CreateAsterOldLetter()
    {
        CreateReadableStoryItem(VictimNoteTpl, AsterOldLetterTpl, "item_info_note_aster_oldletter",
            new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "一张整洁的老旧字条", ShortName = "字条",
                    Description = "一张字条，一份信物，上面写着伊琳娜托付给Aster的话语。" },
            }, "伊琳娜老旧字条");
    }

    private List<string> GetItemNotePages(string tpl, string lang)
    {
        var result = new List<string>();
        if (_questConfig?.Items == null || !_questConfig.Items.TryGetValue(tpl, out ItemLocalesConfig? cfg) || cfg == null)
        {
            return result;
        }
        ItemLocaleLang? l = lang switch
        {
            "ch" => cfg.Ch,
            _ => null // v4.2.4：en/ru 笔记页一律来自 data/locales 语言文件
        };
        if (l == null) return result;
        foreach (string? raw in new[] { l.NotePage1, l.NotePage2, l.NotePage3, l.NotePage4, l.NotePage5, l.NotePage6 })
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                result.Add(BuildNotePageText(raw, tpl));
            }
        }
        return result;
    }

    private static string BuildNotePageText(string? raw, string tpl)
    {
        // 老旧字条（AsterOldLetterTpl）与实验员笔记（AsterResearcherNoteTpl）阅读文本左对齐；其余笔记沿用原生居中。
        string align = tpl == AsterOldLetterTpl || tpl == AsterResearcherNoteTpl ? "left" : "center";
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "<align=\"center\"><size=18>····</size></align>";
        }
        string t = raw.Trim();
        if (t.StartsWith("<align", StringComparison.OrdinalIgnoreCase) || t.StartsWith("<size", StringComparison.OrdinalIgnoreCase))
        {
            return raw!;
        }
        return "<align=\"" + align + "\"><size=18>" + raw + "</size></align>";
    }

    // ==================== 伊琳娜的万能开锁器（机械钥匙，7 次；客户端 AsterMasterKey 插件使其开所有门锁/箱子/后备箱）====================
    private void CreateAsterMasterKey()
    {
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(CultKeyTpl),
            NewId = new MongoId(AsterMasterKeyTpl),
            ParentId = new MongoId(KeyMechanicalParentId),
            NewItemName = "item_key_master_aster",
            OverrideProperties = new TemplateItemProperties
            {
                MaximumNumberOfUsage = 7,
                CanSellOnRagfair = false,
                QuestItem = false
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(AsterMasterKeyTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails
                {
                    Name = "伊琳娜的万能开锁器",
                    ShortName = "万能开锁器",
                    Description = "开锁器上挂着一个小小的牌子，上面写着：Aster。如果你再把我教给你的开锁方法用在打开厨房门上偷吃零食的话，晚上你就别想睡觉了。"
                },
            })
        }, null);
        if (!result.Success)
        {
            _logger.Warning("[Aster] Master key creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        ItemCreated("[Aster] Master key created: " + (string)result.ItemId);
        FixClobberedProps(CultKeyTpl, AsterMasterKeyTpl);
        EnforceMasterKeyProps();
    }

    // FixClobberedProps 会把 CanSellOnRagfair 恢复成源值（符号钥匙为 true），此处再强制回写；固定 7 次
    private void EnforceMasterKeyProps()
    {
        if (_templateTable.Items.TryGetValue(new MongoId(AsterMasterKeyTpl), out TemplateItem? item) && item.Properties != null)
        {
            item.Properties.MaximumNumberOfUsage = 7;
            item.Properties.CanSellOnRagfair = false;
            item.Properties.QuestItem = false;
            ItemEnforced("[Aster] Enforced master key props: uses=" + item.Properties.MaximumNumberOfUsage
                + " W=" + item.Properties.Width + " H=" + item.Properties.Height
                + " Weight=" + item.Properties.Weight);
        }
        else
        {
            _logger.Warning("[Aster] Cannot enforce master key props: template not found: " + AsterMasterKeyTpl);
        }
    }

    // ==================== 64 号房鹦鹉刷点注入

    private void InjectAsterParrotSpawns()
    {
        try
        {
            var streetsLoot = _locationTable.TarkovStreets?.LooseLoot;
            if (streetsLoot == null)
            {
                _logger.Warning("[Aster] Cannot inject parrot spawns: streets LooseLoot is null");
                return;
            }

            // Concordia 64 号公寓（Kochnev 公寓）房间中央玩家实测点，由 AsterCoord 进局采集。
            // 运行时在普通刷点中找最近的真实表面（半径 2m），吸附到本房间 battery_Kochnev_Rare
            // 刷点（约 1.49m，确认在 64 房内、不会跨墙），把任务鹦鹉克隆为强制点；不新建客户端体积、不做任何轮询。
            const float anchorX = 276.7444f;
            const float anchorY = 7.872036f;
            const float anchorZ = 386.4399f;

            streetsLoot.AddTransformer(looseLoot =>
            {
                if (looseLoot?.Spawnpoints == null || looseLoot.SpawnpointsForced == null)
                {
                    return looseLoot;
                }

                Spawnpoint? anchor = null;
                double best = 2.0;
                foreach (Spawnpoint sp in looseLoot.Spawnpoints)
                {
                    SpawnpointTemplate? t = sp.Template;
                    if (t == null)
                    {
                        continue;
                    }
                    Vector3 p = t.Position;
                    double dx = p.X - anchorX;
                    double dy = p.Y - anchorY;
                    double dz = p.Z - anchorZ;
                    double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (dist < best)
                    {
                        best = dist;
                        anchor = sp;
                    }
                }

                if (anchor?.Template == null)
                {
                    _logger.Warning("[Aster] Parrot anchor surface not found near Concordia 64 master bedroom; no spawn injected");
                    return looseLoot;
                }

                Spawnpoint anchorSp = anchor!;
                SpawnpointTemplate anchorTpl = anchorSp.Template!;
                SpawnpointTemplate newTpl = anchorTpl with
                {
                    Id = anchorTpl.Id + "_aster_parrot",
                    IsGroupPosition = false,
                    GroupPositions = new List<GroupPosition>(),
                    Items = new List<SptLootItem>
                    {
                        new SptLootItem
                        {
                            Id = new MongoId(),
                            Template = new MongoId(AsterParrotTpl)
                        }
                    }
                };

                List<Spawnpoint> forced = new List<Spawnpoint>(looseLoot.SpawnpointsForced);
                forced.Add(anchorSp with
                {
                    Probability = 1.0,
                    ItemDistribution = null,
                    Template = newTpl
                });
                looseLoot.SpawnpointsForced = forced;
                SpawnInjected("[Aster] Injected 1 Aster parrot forced spawnpoint into Concordia 64 master bedroom (anchor dist=" + best.ToString("0.00") + "m)");
                return looseLoot;
            });
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] Failed to inject parrot spawns: " + ex.Message);
        }
    }

    // ==================== v2.16 章节/新任务固定刷点（研究文件 / 邪教徒笔记 / 护甲板）====================

    private sealed record StorySpawnSpec(float X, float Y, float Z, string Tpl, double Snap, bool ForcePos, string Suffix, string Label, bool FallbackForce = false);

    // 按 LocationTable 属性名取地图（属性名未知时回退遍历，找 Base.Id 匹配）
    private Location? GetLocationForSpawn(string locationId, params string[] propNames)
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
                Detail("[Aster] Location matched by Base.Id " + locationId + " via property " + prop.Name);
                return loc;
            }
        }
        _logger.Warning("[Aster] Location not found for spawn injection: " + locationId + " (tried: " + string.Join(",", propNames) + ")");
        return null;
    }

    private void InjectAsterStorySpawns()
    {
        // 街区：研究文件 + 邪教房1护身符（同坐标，吸附到相邻表面）+ 邪教房2护身符
        InjectStorySpawnsInto(_locationTable.TarkovStreets, "TarkovStreets", new List<StorySpawnSpec>
        {
            new StorySpawnSpec(-130.8188f, 9.921559f, 269.1016f, AsterResearchFileTpl, 2.0, false, "researchfile", "街区邪教房-研究文件"),
            new StorySpawnSpec(-130.8188f, 9.921559f, 269.1016f, AsterCultAmuletTpl, 2.0, false, "cultamu1", "街区邪教房1-邪教徒护身符"),
            new StorySpawnSpec(188.4273f, 1.202137f, 225.1294f, AsterCultAmulet2Tpl, 2.0, false, "cultamu2", "街区邪教房2-邪教徒护身符"),
            // q25 药物：三个药店，吸附附近原生刷点；附近无刷点（超半径）时才强制放到 surface 坐标
            new StorySpawnSpec(-57.80835f, 4.409062f, 340.1971f, AsterStreetPropranololTpl, 2.0, false, "drug1", "街区药店1-普萘洛尔"),
            new StorySpawnSpec(51.25134f, 4.083942f, 154.782f, AsterSedativeTpl, 2.0, false, "drug2", "街区药店2-强效镇静剂"),
            new StorySpawnSpec(87.55058f, 5.487781f, -278.0865f, AsterTrazodoneTpl, 2.0, false, "drug3", "街区药店3-曲唑酮"),
            // q30：芭蕾舞者家（伊琳娜旧宅），空白卡片 + 特殊注射器，吸附到两个不同原生表面；注射器附近无点才强制
            new StorySpawnSpec(36.41417f, 13.07655f, 151.3206f, AsterBlankCardTpl, 2.0, false, "blankcard", "街区芭蕾舞者家-空白卡片", true),
            new StorySpawnSpec(39.59414f, 12.93521f, 156.3007f, AsterSpecialSyringeTpl, 2.0, false, "specialsyringe", "街区芭蕾舞者家-特殊注射器", true),
            // 太妃糖：在坐标 (34.86574, 3.623158, 222.0484) 附近的原生食物刷点（food_zone_Leo_Rare (90)，约 0.23m）每局固定额外刷一包
            new StorySpawnSpec(34.86574f, 3.623158f, 222.0484f, AsterToffeeTpl, 2.0, false, "toffee_p3", "街区太妃糖固定点")
        });

        // 储备站：邪教徒笔记 + 邪教房1护身符（同坐标，吸附到相邻表面）+ 邪教房2护身符
        InjectStorySpawnsInto(_locationTable.RezervBase, "RezervBase", new List<StorySpawnSpec>
        {
            new StorySpawnSpec(191.1938f, -5.489208f, -225.767f, AsterCultNoteTpl, 2.0, false, "cultnote", "储备站邪教房-邪教徒笔记"),
            new StorySpawnSpec(191.1938f, -5.489208f, -225.767f, AsterReserveCultAmuletTpl, 2.0, false, "cultamu1", "储备站邪教房1-邪教徒护身符"),
            new StorySpawnSpec(-154.6487f, -7.864193f, 73.86721f, AsterReserveCultAmulet2Tpl, 2.0, false, "cultamu2", "储备站邪教房2-邪教徒护身符")
        });

        // 中心区 Ground Zero 有低等级（Sandbox）与高等级（Sandbox_high）两版，数据独立，都要注入：
        //  - fusion 二楼：被贯穿的 Granit 插板（黑色军团）与 .50 子弹（同点，v3.5.9 回退）
        List<StorySpawnSpec> groundZero = new List<StorySpawnSpec>
        {
            new StorySpawnSpec(108.2183f, 30.73139f, 152.209f, AsterArmorPlateTpl, 2.5, false, "ferrorig", "中心区fusion-Granit插板"),
            new StorySpawnSpec(108.2183f, 30.73139f, 152.209f, Aster50CalTpl, 2.5, false, "ammo50", "中心区fusion-.50子弹")
        };
        InjectStorySpawnsInto(_locationTable.Sandbox, "Sandbox", groundZero);
        InjectStorySpawnsInto(_locationTable.SandboxHigh, "Sandbox_high", groundZero);

        // 森林锯木厂小屋（ForcePos 精确坐标）：
        //  - 整洁的老旧字条（章节二 Story7，沿用原版 Therapist「供给计划」0052 文件夹 forced 点）
        //  - 普萘洛尔特效药（q21 猎人的忠告）：放到老旧字条同一间屋子里的原生食物刷点 (-1.83, -0.48, -81.40)，
        //    该点 looseLoot 模板 19/19 全是食物，与字条相距约 1.8m（原来是另一个屋子里的点）
        InjectStorySpawnsInto(_locationTable.Woods, "Woods", new List<StorySpawnSpec>
        {
            new StorySpawnSpec(-3.322f, -1.4843f, -81.1259f, AsterOldLetterTpl, 2.0, true, "oldletter", "森林锯木厂-老旧字条"),
            new StorySpawnSpec(-1.83f, -0.48f, -81.40f, AsterPropranololTpl, 2.0, false, "propranolol", "森林锯木厂-普萘洛尔")
        });

        // 迷宫：实验员笔记（q29），吸附到原生厚日记本刷点（笔记类表面），无玩家实测坐标时直接用原生刷点位置
        InjectStorySpawnsInto(_locationTable.Labyrinth, "Labyrinth", new List<StorySpawnSpec>
        {
            new StorySpawnSpec(-16.457003f, 1.2379999f, 8.860001f, AsterResearcherNoteTpl, 2.0, false, "researchernote", "迷宫-实验员笔记")
        });

        // 实验室：零号溶剂（q31），玩家实测地表坐标（surface -109.564, 1.446902, -443.3197），
        // 附近无原生刷点时强制放到该坐标
        InjectStorySpawnsInto(_locationTable.Laboratory, "Laboratory", new List<StorySpawnSpec>
        {
            new StorySpawnSpec(-109.564f, 1.446902f, -443.3197f, AsterSalineSolutionTpl, 2.0, false, "zerosolvent", "实验室-零号溶剂", true)
        });

        // 新版本实验室事件图（laboratory_event）：零号溶剂同样注入新图
        Location? labEvent = GetLocationForSpawn("laboratory_event", "LaboratoryEvent");
        if (labEvent != null)
        {
            InjectStorySpawnsInto(labEvent, "LaboratoryEvent", new List<StorySpawnSpec>
            {
                new StorySpawnSpec(-109.564f, 1.446902f, -443.3197f, AsterSalineSolutionTpl, 2.0, false, "zerosolvent", "实验室事件图-零号溶剂", true)
            });
        }

        // v2.35 工厂：信使的信件（q34），文档指定工厂；日夜两版地图数据独立，都注入。
        // v4.6.0：微调坐标到 mix trash (23) 垃圾桶刷点旁，避免吸附到最近的 Flyer 墙上传单(0.71m)。
        Location? factoryDay = GetLocationForSpawn("factory4_day", "FactoryDay", "Factory", "Factory4Day");
        if (factoryDay != null)
        {
            InjectStorySpawnsInto(factoryDay, "FactoryDay", new List<StorySpawnSpec>
            {
                new StorySpawnSpec(-19.0f, 1.14f, 22.7f, MessengerLetterTpl, 2.0, false, "courierletter", "工厂-信使的信件")
            });
        }
        Location? factoryNight = GetLocationForSpawn("factory4_night", "FactoryNight", "Factory4Night");
        if (factoryNight != null)
        {
            InjectStorySpawnsInto(factoryNight, "FactoryNight", new List<StorySpawnSpec>
            {
                new StorySpawnSpec(-19.0f, 1.14f, 22.7f, MessengerLetterTpl, 2.0, false, "courierletter", "工厂(夜)-信使的信件")
            });
        }

        // 新版本工厂事件图（factory_event）：信使的信件同样注入新图
        Location? factoryEvent = GetLocationForSpawn("factory_event", "FactoryEvent");
        if (factoryEvent != null)
        {
            InjectStorySpawnsInto(factoryEvent, "FactoryEvent", new List<StorySpawnSpec>
            {
                new StorySpawnSpec(-19.0f, 1.14f, 22.7f, MessengerLetterTpl, 2.0, false, "courierletter", "工厂事件图-信使的信件")
            });
        }

        // v2.35 灯塔：伊琳娜的手枪（q35），玩家实测地表坐标（surface 178.196, 0.568353, -488.3577），
        // 附近无原生刷点时强制放到该坐标
        Location? lighthouse = GetLocationForSpawn("Lighthouse", "Lighthouse");
        if (lighthouse != null)
        {
            InjectStorySpawnsInto(lighthouse, "Lighthouse", new List<StorySpawnSpec>
            {
                new StorySpawnSpec(178.196f, 0.038353f, -488.3577f, IrinaNecklaceTpl, 2.0, false, "irinanecklace", "灯塔海边-伊琳娜的项链", true)
            });
        }
    }

    private void InjectStorySpawnsInto(Location? location, string mapLabel, List<StorySpawnSpec> specs)
    {
        var looseLoot = location?.LooseLoot;
        if (looseLoot == null)
        {
            _logger.Warning("[Aster] Cannot inject story spawns into " + mapLabel + ": LooseLoot null");
            return;
        }

        looseLoot.AddTransformer(ll =>
        {
            if (ll?.Spawnpoints == null || ll.SpawnpointsForced == null)
            {
                return ll;
            }

            List<Spawnpoint> forced = new List<Spawnpoint>(ll.SpawnpointsForced);
            // 同坐标的多个 spec 不能吸附到同一个刷点：记录已用锚点 Template.Id，后续 spec 选最近的未用锚点
            HashSet<string> usedAnchorIds = new HashSet<string>();
            foreach (StorySpawnSpec spec in specs)
            {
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

                if (nearest?.Template == null)
                {
                    _logger.Warning("[Aster] story spawn anchor not found for " + spec.Label + " @ " + mapLabel);
                    continue;
                }
                if (!spec.ForcePos && !spec.FallbackForce && best > spec.Snap)
                {
                    _logger.Warning("[Aster] story spawn anchor too far (" + best.ToString("0.00") + "m) for " + spec.Label + " @ " + mapLabel + "; not injected");
                    continue;
                }

                // 吸附优先：吸附半径内直接使用原生刷点位置；只有开启 FallbackForce 且附近没有刷点（超半径）时，才强制放到给定坐标
                bool useForce = spec.ForcePos || (spec.FallbackForce && best > spec.Snap);
                SpawnpointTemplate src = nearest.Template!;
                Vector3 newPos = useForce ? new Vector3(spec.X, spec.Y, spec.Z) : src.Position;
                MongoId newItemId = new MongoId();
                List<SptLootItem> newItems = new List<SptLootItem>
                {
                    new SptLootItem { Id = newItemId, Template = new MongoId(spec.Tpl) }
                };
                SpawnpointTemplate newTpl;
                if (useForce)
                {
                    // 强制放置：干净的标准任务物品刷点，不借用附近原生模板（避免 Root/分类不兼容）
                    newTpl = new SpawnpointTemplate
                    {
                        Id = "aster_force_" + spec.Suffix,
                        IsContainer = false,
                        UseGravity = false,
                        RandomRotation = false,
                        Position = newPos,
                        Rotation = new Vector3(0, 0, 0),
                        IsAlwaysSpawn = true,
                        IsGroupPosition = false,
                        GroupPositions = new List<GroupPosition>(),
                        Root = (string) newItemId,
                        Items = newItems
                    };
                }
                else
                {
                    // 吸附：借用原生刷点位置，Root 指向新物品
                    newTpl = src with
                    {
                        Id = src.Id + "_aster_" + spec.Suffix,
                        IsGroupPosition = false,
                        GroupPositions = new List<GroupPosition>(),
                        Position = newPos,
                        Root = (string) newItemId,
                        Items = newItems
                    };
                }
                forced.Add(nearest! with
                {
                    Probability = 1.0,
                    ItemDistribution = null,
                    Template = newTpl
                });
                usedAnchorIds.Add(src.Id);
                SpawnInjected("[Aster] Injected story spawn " + spec.Label + " @ " + mapLabel
                    + " (anchor=" + best.ToString("0.00") + "m, " + (useForce ? "force-placed" : "snapped") + ")");
            }
            ll.SpawnpointsForced = forced;
            return ll;
        });
    }

    // ==================== 白名单 ====================

    private List<string> BuildBarterWhitelist()
    {
        // 交换用物品仅限定贵重物品：Jewelry(珠宝) 分类全部模板（本版本共 76 个）
        return CollectCategoryTemplates(JewelryParentId);
    }

    private List<string> CollectCategoryTemplates(string rootId)
    {
        List<string> list = new List<string>();
        CollectCategoryTemplatesRecursive(rootId, list);
        Detail("[Aster] Category " + rootId + " whitelist size: " + list.Count);
        return list;
    }

    private void CollectCategoryTemplatesRecursive(string nodeId, List<string> result)
    {
        MongoId parentId = new MongoId(nodeId);
        foreach (KeyValuePair<MongoId, TemplateItem> item in _templateTable.Items)
        {
            if (item.Value.Parent == parentId)
            {
                if (item.Value.Type == "Item")
                {
                    result.Add((string)item.Key);
                }
                else
                {
                    CollectCategoryTemplatesRecursive((string)item.Key, result);
                }
            }
        }
    }

    private void EnforceV14ItemProps(string tplId)
    {
        if (_templateTable.Items.TryGetValue(new MongoId(tplId), out var item) && item.Properties != null)
        {
            item.Properties.CanSellOnRagfair = false;
            item.Properties.DiscardLimit = -1.0;
            ItemEnforced("[Aster] Enforced v1.4 props for " + tplId + ": CanSellOnRagfair=false, DiscardLimit=-1");
        }
        else
        {
            _logger.Warning("[Aster] Cannot enforce props for " + tplId + ": template not found");
        }
    }

    // 太妃糖售卖规则：其他商人一律不收（写入各商人 items_buy_prohibited.id_list，服务端 TraderHelper.TraderBuysItem 直接拒收），
    // 只有 Leaf 商店（65a0000000000000000000e9）保持可收购；跳蚤市场由 CanSellOnRagfair=false + ragfair 黑名单双保险。
    private void EnforceToffeeSellRules()
    {
        try
        {
            MongoId toffee = new MongoId(AsterToffeeTpl);
            MongoId leafId = new MongoId("65a0000000000000000000e9");
            int blocked = 0;
            foreach (KeyValuePair<MongoId, Trader> kv in _tradersTable)
            {
                if (kv.Key == leafId)
                {
                    continue; // Leaf 的商店继续收购太妃糖
                }
                TraderBase? tb = kv.Value?.Base;
                if (tb?.ItemsBuy == null)
                {
                    continue; // 本就不收货的商人（例如 Aster 自己）无需处理
                }
                if (tb.ItemsBuyProhibited == null)
                {
                    tb.ItemsBuyProhibited = new ItemBuyData
                    {
                        Category = new HashSet<MongoId>(),
                        IdList = new HashSet<MongoId>()
                    };
                }
                if (tb.ItemsBuyProhibited.Category == null)
                {
                    tb.ItemsBuyProhibited.Category = new HashSet<MongoId>();
                }
                if (tb.ItemsBuyProhibited.IdList == null)
                {
                    tb.ItemsBuyProhibited.IdList = new HashSet<MongoId>();
                }
                if (tb.ItemsBuyProhibited.IdList.Add(toffee))
                {
                    blocked++;
                }
            }
            Detail("[Aster] Toffee sell rules: prohibited for " + blocked + " traders (Leaf shop keeps buying)");
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] EnforceToffeeSellRules failed: " + ex.Message);
        }
    }

    // 太妃糖刷新：复用原版白糖的刷新参数——所有地图的 looseLoot 里，凡候选列表含原版糖（59e3577886f774176a362503）的普通食物散落点，
    // 按原版糖的同一 composedKey 权重追加一条太妃糖候选（同点位概率、同相对权重，等于把原版糖在该点的候选池复制一份给它）。
    private void InjectAsterToffeeSpawns()
    {
        try
        {
            MongoId sugar = new MongoId(SugarBaseTpl);
            MongoId toffee = new MongoId(AsterToffeeTpl);
            // 运动包 / 抽屉：按每张地图容器池当前总权重 + itemcountDistribution（容器实际抽几次）反算权重，
            // 目标是“打开一个该类容器至少出一盒太妃糖”的实际概率：运动包 6%，抽屉 4%。
            // SPT 生成容器时先按 itemcountDistribution 掷抽取次数 k，再按权重有放回抽 k 次；
            // 因此不能再用 weight = total * p / (1 - p)（那只对 k=1 成立，抽屉有概率抽 0 个、运动包常抽 2~3 个）。
            const float DuffleToffeeProbability = 0.06f;
            const float DrawerToffeeProbability = 0.04f;
            const float LooseToffeeWeightMultiplier = 4.0f; // 散落物资点：太妃糖权重 = 原版糖权重的 4 倍（较此前 2 倍翻倍）
            HashSet<string> duffleContainerIds = new HashSet<string> { "578f87a3245977356274f2cb", "61aa1e9a32a4743c3453d2cf" };
            const string DrawerContainerId = "578f87b7245977356274f2cd";
            // 夹克（衣服）本身不含原版糖：直接用预先算好的固定权重注入，运行期不做任何概率计算（和原版条目一样只是静态权重）。
            // 目标：夹克单容器约 6.5%（5%~8%）；具体生成时仍按原版机制随机浮动。
            // 不含黄色任务夹克 lc_cloth_jacket_yellow_quest（5937ef2b86f77408a47244b3，只刷任务钥匙）。
            Dictionary<string, Dictionary<string, float>> extraWeightsByMap = new Dictionary<string, Dictionary<string, float>>
            {
                ["Bigmap"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 13148f, ["59387ac686f77401442ddd61"] = 233f, ["5914944186f774189e5e76c2"] = 3f, ["578f87b7245977356274f2cd"] = 18861f },
                ["Factory4Day"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 7254f, ["578f87b7245977356274f2cd"] = 2585f },
                ["Factory4Night"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 7170f, ["578f87b7245977356274f2cd"] = 2555f },
                ["FactoryEvent"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 522f, ["578f87b7245977356274f2cd"] = 351f },
                ["Interchange"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 8325f, ["578f87b7245977356274f2cd"] = 12171f },
                ["Laboratory"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 3197f, ["578f87b7245977356274f2cd"] = 11619f },
                ["LaboratoryDark"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 815f, ["578f87b7245977356274f2cd"] = 2961f },
                ["LaboratoryEvent"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 3156f, ["578f87b7245977356274f2cd"] = 11469f },
                ["Labyrinth"] = new Dictionary<string, float> { ["67adf4a95247ac91530fcec7"] = 152f },
                ["Lighthouse"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 17527f, ["578f87b7245977356274f2cd"] = 24588f },
                ["RezervBase"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 13276f, ["578f87b7245977356274f2cd"] = 86906f },
                ["Sandbox"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 469f, ["578f87b7245977356274f2cd"] = 13675f },
                ["SandboxHigh"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 854f, ["578f87b7245977356274f2cd"] = 24917f },
                ["Shoreline"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 15014f, ["578f87b7245977356274f2cd"] = 14165f },
                ["TarkovStreets"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 18300f, ["578f87b7245977356274f2cd"] = 122161f },
                ["Terminal"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 579f, ["578f87b7245977356274f2cd"] = 756f },
                ["Woods"] = new Dictionary<string, float> { ["578f8778245977358849a9b5"] = 5895f, ["578f87b7245977356274f2cd"] = 12182f }
            };
            int attached = 0;
            foreach (System.Reflection.PropertyInfo prop in typeof(LocationTable).GetProperties())
            {
                if (prop.PropertyType != typeof(Location))
                {
                    continue;
                }
                if (prop.GetValue(_locationTable) is not Location loc)
                {
                    continue;
                }
                var looseLoot = loc.LooseLoot;
                if (looseLoot == null)
                {
                    continue;
                }
                string mapLabel = prop.Name;
                extraWeightsByMap.TryGetValue(mapLabel, out Dictionary<string, float>? extraWeights);
                looseLoot.AddTransformer(ll =>
                {
                    if (ll?.Spawnpoints == null)
                    {
                        return ll;
                    }
                    int addedPoints = 0, addedCandidates = 0;
                    List<Spawnpoint> outPoints = new List<Spawnpoint>();
                    foreach (Spawnpoint sp in ll.Spawnpoints)
                    {
                        SpawnpointTemplate? tpl = sp.Template;
                        if (tpl?.Items == null || sp.ItemDistribution == null)
                        {
                            outPoints.Add(sp);
                            continue;
                        }
                        List<SptLootItem> items = tpl.Items as List<SptLootItem> ?? tpl.Items.ToList();
                        if (!items.Any(it => it.Template == sugar))
                        {
                            outPoints.Add(sp);
                            continue;
                        }
                        List<LooseLootItemDistribution> dist = sp.ItemDistribution as List<LooseLootItemDistribution> ?? sp.ItemDistribution.ToList();
                        HashSet<string> usedKeys = new HashSet<string>();
                        foreach (SptLootItem it in items)
                        {
                            if (it.ComposedKey != null) usedKeys.Add(it.ComposedKey);
                        }
                        foreach (LooseLootItemDistribution d in dist)
                        {
                            if (d.ComposedKey?.Key != null) usedKeys.Add(d.ComposedKey.Key);
                        }
                        bool changed = false;
                        foreach (SptLootItem sugarItem in items.Where(it => it.Template == sugar).ToList())
                        {
                            if (sugarItem.ComposedKey == null) continue;
                            if (items.Any(it => it.Template == toffee && it.ComposedKey == sugarItem.ComposedKey)) continue; // 已注入过
                            LooseLootItemDistribution? sugarDist = dist.FirstOrDefault(d => d.ComposedKey?.Key == sugarItem.ComposedKey);
                            if (sugarDist == null) continue;
                            string newKey = NextFreeComposedKey(usedKeys);
                            usedKeys.Add(newKey);
                            items.Add(sugarItem with { Id = new MongoId(), Template = toffee, ComposedKey = newKey });
                            dist.Add(new LooseLootItemDistribution
                            {
                                ComposedKey = new ComposedKey { Key = newKey },
                                RelativeProbability = sugarDist.RelativeProbability * LooseToffeeWeightMultiplier
                            });
                            changed = true;
                            addedCandidates++;
                        }
                        if (changed)
                        {
                            outPoints.Add(sp with { Template = tpl with { Items = items }, ItemDistribution = dist });
                            addedPoints++;
                        }
                        else
                        {
                            outPoints.Add(sp);
                        }
                    }
                    if (addedPoints > 0)
                    {
                        ll.Spawnpoints = outPoints;
                        SpawnInjected("[Aster] Injected toffee into " + addedPoints + " food spawnpoints (" + addedCandidates + " candidates) on " + mapLabel);
                    }
                    return ll;
                });
                attached++;
                // 静态容器（箱子/柜子/冰箱等）里也会按 staticLoot.json 的 itemDistribution 刷原版糖；
                // 同样按“同权重追加一条太妃糖候选”的方式注入，保证太妃糖确实进入常规静态战利品池（幂等，重复触发不会重复追加）。
                var staticLoot = loc.StaticLoot;
                if (staticLoot != null)
                {
                    bool staticLogged = false;
                    staticLoot.AddTransformer(sl =>
                    {
                        if (sl == null)
                        {
                            return sl;
                        }
                        int containers = 0, entries = 0, extraContainers = 0;
                        foreach (KeyValuePair<MongoId, StaticLootDetails> kv in sl)
                        {
                            StaticLootDetails? details = kv.Value;
                            if (details?.ItemDistribution == null)
                            {
                                continue;
                            }
                            List<ItemDistribution> distribution = details.ItemDistribution as List<ItemDistribution> ?? details.ItemDistribution.ToList();
                            if (distribution.Any(d => d.Tpl == toffee))
                            {
                                continue; // 已注入过
                            }
                            string containerId = kv.Key.ToString();
                            bool isDuffle = duffleContainerIds.Contains(containerId);
                            bool isDrawer = containerId == DrawerContainerId;
                            if (isDuffle || isDrawer)
                            {
                                double baseTotal = 0;
                                foreach (ItemDistribution d in distribution)
                                {
                                    baseTotal += d.RelativeProbability ?? 0f;
                                }
                                if (baseTotal <= 0)
                                {
                                    continue;
                                }
                                double target = isDuffle ? DuffleToffeeProbability : DrawerToffeeProbability;
                                float weight = ComputeToffeeWeightForTarget(baseTotal, details.ItemCountDistribution, target);
                                distribution.Add(new ItemDistribution { Tpl = toffee, RelativeProbability = weight });
                                details.ItemDistribution = distribution;
                                containers++;
                                entries++;
                                extraContainers++;
                                continue;
                            }
                            List<ItemDistribution> sugarEntries = distribution.Where(d => d.Tpl == sugar).ToList();
                            float extraWeight = 0f;
                            bool isExtra = extraWeights != null && extraWeights.TryGetValue(kv.Key.ToString(), out extraWeight);
                            if (sugarEntries.Count == 0 && !isExtra)
                            {
                                continue;
                            }
                            if (isExtra)
                            {
                                distribution.Add(new ItemDistribution { Tpl = toffee, RelativeProbability = extraWeight });
                                entries++;
                                extraContainers++;
                            }
                            else
                            {
                                foreach (ItemDistribution s in sugarEntries)
                                {
                                    distribution.Add(new ItemDistribution { Tpl = toffee, RelativeProbability = s.RelativeProbability });
                                    entries++;
                                }
                            }
                            details.ItemDistribution = distribution;
                            containers++;
                        }
                        if (containers > 0)
                        {
                            _nSpawn += containers;
                            if (!staticLogged)
                            {
                                staticLogged = true;
                                _logger.Info("[Aster] 太妃糖静态容器池注入 " + mapLabel + ": " + containers + " 个容器类型（含糖容器沿用同权重" + (extraContainers > 0 ? "；夹克约 6.5%、运动包 6%、抽屉 4%，特殊容器 " + extraContainers + " 个" : "") + "）, 追加 " + entries + " 条候选");
                                if (_verboseLoadLog) _logger.Debug("[Aster] Injected toffee into " + containers + " static loot container types on " + mapLabel);
                            }
                        }
                        return sl;
                    });
                }
            }
            Detail("[Aster] Toffee spawn injection attached to " + attached + " maps (loose food points: toffee weight = 4x vanilla sugar)");
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] InjectAsterToffeeSpawns failed: " + ex.Message);
        }
    }

    // 按 SPT 实际抽取流程反算权重：容器先按 itemcountDistribution 决定抽 k 次，再按 relativeProbability 有放回抽 k 次。
    // 出现太妃糖的实际概率 = Σ P(k) * (1 - (total / (total + weight))^k)，用二分求出达到 target 的 weight。
    private static float ComputeToffeeWeightForTarget(double baseTotal, IEnumerable<ItemCountDistribution>? countDistribution, double target)
    {
        if (baseTotal <= 0 || target <= 0)
        {
            return 0f;
        }
        if (target >= 0.999)
        {
            target = 0.999;
        }
        List<(double Probability, int Count)> draws = new List<(double, int)>();
        double countTotal = 0;
        if (countDistribution != null)
        {
            foreach (ItemCountDistribution cd in countDistribution)
            {
                float prob = cd.RelativeProbability ?? 0f;
                if (prob <= 0f) continue;
                int k = cd.Count ?? 0;
                draws.Add((prob, k));
                countTotal += prob;
            }
        }
        if (draws.Count == 0 || countTotal <= 0)
        {
            draws.Clear();
            draws.Add((1.0, 1));
            countTotal = 1.0;
        }
        double Effective(double weight)
        {
            if (weight <= 0) return 0.0;
            double noToffeePerDraw = baseTotal / (baseTotal + weight);
            double result = 0.0;
            foreach ((double Probability, int Count) d in draws)
            {
                result += (d.Probability / countTotal) * (1.0 - Math.Pow(noToffeePerDraw, d.Count));
            }
            return result;
        }
        double lo = 0.0;
        double hi = Math.Max(baseTotal * target / (1.0 - target), 0.01);
        while (Effective(hi) < target && hi < baseTotal * 1e6)
        {
            hi *= 2.0;
        }
        for (int i = 0; i < 80; i++)
        {
            double mid = (lo + hi) * 0.5;
            if (Effective(mid) < target) lo = mid;
            else hi = mid;
        }
        return (float)Math.Round((lo + hi) * 0.5, 2);
    }

    private static string NextFreeComposedKey(HashSet<string> used)
    {
        // composedKey 由客户端/服务端当作候选字典键，保证点内唯一即可；沿用原版的纯数字风格
        long seed = 700000000L + AsterToffeeTpl.GetHashCode() % 100000000L;
        if (seed < 0) seed = -seed;
        while (true)
        {
            string k = seed.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (used.Add(k))
            {
                return k;
            }
            seed++;
        }
    }

    // ==================== 任务 ====================

    // ==================== 主线章节框架（测试版） ====================

    private void CreateQuestChapterFramework()
    {
        // —— 章节容器：instantComplete，AFF 列出全部 5 个阶段（BuildTaskChapters/FirstTaskOf 据此建立“任务→章节”映射）。
        // 阶段5 永不完成，容器保持 Started（连载）；AFS 为空，与原版章节容器一致，由隐藏 starter 启动。 ——
        Quest chapter = new Quest
        {
            Id = new MongoId(QuestChapterId),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>(),
                AvailableForFinish = new List<QuestCondition>
                {
                    QuestStatusCondition(E[0], 0, QuestStory1Id, QuestStatusEnum.Success),
                    QuestStatusCondition(E[1], 1, QuestStory2Id, QuestStatusEnum.Success),
                    QuestStatusCondition(E[2], 2, QuestStory3Id, QuestStatusEnum.Success),
                    QuestStatusCondition(E[3], 3, QuestStory4Id, QuestStatusEnum.Success),
                    QuestStatusCondition(E[4], 4, QuestStory5Id, QuestStatusEnum.Success),
                    QuestStatusCondition(Chapter1Story9AFFCondId, 5, QuestStory9Id, QuestStatusEnum.Success),
                    QuestStatusCondition(Chapter1Story10AFFCondId, 6, QuestStory10Id, QuestStatusEnum.Success),
                    QuestStatusCondition(W[23], 7, QuestStory12Id, QuestStatusEnum.Success)
                },
                Fail = new List<QuestCondition>()
            },
            Description = QuestChapterId + " description",
            FailMessageText = "",
            Name = QuestChapterId + " name",
            Note = QuestChapterId + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            // 章节横幅（banner）= Aster.png；故事章节图标（100x100）= chapter_icon_aster.png
            Image = "/files/quest/icon/aster/aster",
            Icon = Chapter1IconPath,
            Type = QuestTypeEnum.Completion,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            StartedMessageText = "",
            SuccessMessageText = "",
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
        CreateQuestResult chapterResult = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = chapter,
            Locales = QuestLocales(QuestChapterId, new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = "忘川归人，踏雪寻春",
                ["description"] = "",
                ["note"] = "",
                ["startedMessageText"] = "",
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(chapterResult, "QuestChapter Aster篇章");

        // —— 隐藏 starter：1 号任务（q1 初始）完成即 instantComplete；章节一旦 Started，starter 自动 Fail ——
        Quest starter = new Quest
        {
            Id = new MongoId(QuestStarterId),
            CanShowNotificationsInGame = false,
            Conditions = new QuestConditionTypes
            {
                // AFS 也要求 q1 完成：q1 前隐藏 starter 不会被状态机自动 Started，章节完全不启动；
                // q1 后由 SyncStoryNotesPatch 收敛为 Success（instantComplete 仅客户端生效，隐藏 starter 无客户端接取动作）。
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(E[5], 0, Quest1Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    QuestStatusCondition(E[6], 0, Quest1Id, QuestStatusEnum.Success)
                },
                Fail = new List<QuestCondition>
                {
                    QuestStatusCondition(E[7], 0, QuestChapterId, QuestStatusEnum.Started)
                }
            },
            Description = QuestStarterId + " description",
            FailMessageText = "",
            Name = QuestStarterId + " name",
            Note = QuestStarterId + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = QuestTypeEnum.Discover,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = true,
            StartedMessageText = "",
            SuccessMessageText = "",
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
        CreateQuestResult starterResult = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = starter,
            Locales = QuestLocales(QuestStarterId, new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = "Aster 篇章·启程",
                ["description"] = "",
                ["note"] = "完成 Aster 的初始任务后开启篇章",
                ["startedMessageText"] = "",
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(starterResult, "QuestStarter 进入中心区");

        // —— 注册主线章节：MainQuestNotes（服务端章节归属判定）+ globals QuestSettings.Chapters（主线轨道顺序）。
        // 只注册 5 个阶段的 Started 笔记（按用户要求不写完成笔记）。 ——
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = MainQuestNoteId,
            ChapterId = QuestChapterId,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story2StartedNoteId,
            ChapterId = QuestChapterId,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story3StartedNoteId,
            ChapterId = QuestChapterId,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story4StartedNoteId,
            ChapterId = QuestChapterId,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story5StartedNoteId,
            ChapterId = QuestChapterId,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story9StartedNoteId,
            ChapterId = QuestChapterId,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story10StartedNoteId,
            ChapterId = QuestChapterId,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story12StartedNoteId,
            ChapterId = QuestChapterId,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story12SuccessNoteId,
            ChapterId = QuestChapterId,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _globalTable.Configuration.QuestSettings.Chapters.Add(new QuestChapter
        {
            ChapterId = QuestChapterId
        });
        _logger.Info("[Aster] Story chapter registered (8 stages): " + QuestChapterId + " (starter: " + QuestStarterId + ")");
    }

    // ==================== 章节专属 story 任务（instantComplete，仅绑定 Started 笔记） ====================

    private void CreateStoryQuest1()
    {
        string q = QuestStory1Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story1",
            "Aster，一位满身都是疑点的少女，没有和商人交易过的她对物价一无所知，但所幸你天生心地善良，就算她没有多少钱，你也愿意帮助她。",
            "");
        string goalText = "帮助Aster发布寻人委托。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>(),
                AvailableForFinish = new List<QuestCondition>
                {
                    QuestStatusCondition(E[8], 0, Quest25Id, QuestStatusEnum.Success)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = MainQuestNoteId,
                ["Success"] = null,
                ["Fail"] = null
            },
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
                ["Success"] = new List<Reward>
                {
                    ExpReward(D[38], 5000.0),
                    StandingReward(D[39], TraderId, 0.2)
                },
                ["Fail"] = new List<Reward>()
            },
            Status = QuestStatusEnum.AvailableForStart,
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
        ApplyQuestFields("story1", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [E[8]] = goalText,
                [MainQuestNoteId + " questNoteText"] = noteStarted
            }, new Dictionary<string, string>
            {
                ["name"] = "初识",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest1 初识");
    }

    private void CreateStoryQuest2()
    {
        string q = QuestStory2Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story2",
            "你和Aster彼此交换信物，正式立下了誓约，她会用自己的方式帮助你，而你要履行的誓约，是帮助她找到伊琳娜，她的友人。",
            "");
        string goalText = "找到可能导向伊琳娜的线索。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(Story2PrevCondId, 0, QuestStory1Id, QuestStatusEnum.Success),
                    GlobalVariableCondition(E[9], 1, Story2GateVar, 1.0, ">=")
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    QuestStatusCondition(E[10], 0, Quest8Id, QuestStatusEnum.Success)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = Story2StartedNoteId,
                ["Success"] = null,
                ["Fail"] = null
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = "",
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
        ApplyQuestFields("story2", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [E[10]] = goalText,
                [Story2StartedNoteId + " questNoteText"] = noteStarted
            }, new Dictionary<string, string>
            {
                ["name"] = "誓约",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest2 誓约");
    }

    private void CreateStoryQuest3()
    {
        string q = QuestStory3Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story3",
            "Aster向你隐瞒了很多事情，那些药物的来源，她在塔科夫里活下去的方式，重重谜团围绕在她的身边，她的真实目的到底是什么？一个寻找友人的普通人，一个以另一种方式利用你的阴谋家，又或者还有更沉重的秘密隐藏在她的身后？\n在塔科夫里，万事万物都只能谨慎前进，你也不例外，尽早理清Aster的真实身份，寻找隐藏在她身后的秘密，否则，你所交付的信任随时都有可能付诸东流。",
            "");
        string goalText = "搜索可能指向Aster真实身份的信息。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(Story3PrevCondId, 0, QuestStory2Id, QuestStatusEnum.Success),
                    GlobalVariableCondition(E[11], 1, Story3GateVar, 1.0, ">=")
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    FindItemCondition(E[12], 0, AsterResearchFileTpl, 1.0, false)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = LocStreets,
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = Story3StartedNoteId,
                ["Success"] = null,
                ["Fail"] = null
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = "",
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
        ApplyQuestFields("story3", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [E[12]] = goalText,
                [Story3StartedNoteId + " questNoteText"] = noteStarted
            }, new Dictionary<string, string>
            {
                ["name"] = "真实身份",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest3 真实身份");
    }

    private void CreateStoryQuest4()
    {
        string q = QuestStory4Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story4",
            "你找到了一张泰拉集团员工的合照，那上面穿着泰拉集团制服的女孩子引起了你的注意，和Aster同样的发色和瞳色，连脸型都有着几分相似。\n私自揣摩显然是不好的，但这或许能够为你提供一个方向，或许在这场战争开始之前，Aster曾是泰拉集团的员工，或许现在她与你的每一步接触的背后都有无数双眼睛在注视着一切，又或许你早已步入一个天罗地网，无论如何挣扎都只会进入死局。\n将这张照片的信息直接传达给Aster很显然不是明智之举。继续暗中搜查有关Aster的线索吧。",
            "");
        string goalText = "继续搜索可能指向Aster真实身份的信息。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(E[13], 0, QuestStory3Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    FindItemCondition(E[14], 0, AsterCultNoteTpl, 1.0, false)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = LocReserve,
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = Story4StartedNoteId,
                ["Success"] = null,
                ["Fail"] = null
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = "",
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
        ApplyQuestFields("story4", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [E[14]] = goalText,
                [Story4StartedNoteId + " questNoteText"] = noteStarted
            }, new Dictionary<string, string>
            {
                ["name"] = "照片",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest4 照片");
    }

    private void CreateStoryQuest5()
    {
        string q = QuestStory5Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story5",
            "你从邪教徒的笔记中找到了一张让人极度不安的照片，这张照片与Aster究竟有何关联还不得而知，你也难以将这张照片和Aster本人关联起来。\n或许一切都只是你太过敏感了，越是与Aster相处，你就越能感受到这点。Aster不是一个好的欺骗者，对于不想谈论的事情，她只会用一些蹩脚的谎言让你察觉到她不愿意谈论的想法。\n真相到底如何，或许只有Aster自己知道，你能够做的，只有等待她自己向你敞开心扉，或是由你自己一点一点拼凑出一切的真相。",
            "");
        string goalText = "继续搜索可能指向Aster真实身份的信息。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(E[15], 0, QuestStory4Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    // q18 大海完成后，阶段5 翻篇
                    QuestStatusCondition(Story5Quest18AFFCondId, 0, Quest18Id, QuestStatusEnum.Success)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = Story5StartedNoteId,
                ["Success"] = null,
                ["Fail"] = null
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = "",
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
        ApplyQuestFields("story5", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [Story5Quest18AFFCondId] = goalText,
                [Story5StartedNoteId + " questNoteText"] = noteStarted
            }, new Dictionary<string, string>
            {
                ["name"] = "真相",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest5 真相");
    }

    // 章节一目标6 拯救她：q18 大海后开启，q19 恶魔完成后翻篇
    private void CreateStoryQuest9()
    {
        string q = QuestStory9Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story9",
            "Aster陷入了昏迷，一具喷涌着鲜血的尸体在她面前倒下，你知道这并不简单，Aster并不是一个没见过世面的小女孩，会被一具尸体就吓到昏迷，但你现在没有思考的时间了，Aster的痛苦和挣扎即使在昏迷中都能够被你结结实实的感受到。\n拯救她。",
            "");
        string goalText = "帮助Aster脱离昏迷和持续折磨着她的痛苦。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(Story9AFSCondId, 0, QuestStory5Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    QuestStatusCondition(Story9AFFCondId, 0, Quest19Id, QuestStatusEnum.Success)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = Story9StartedNoteId,
                ["Success"] = null,
                ["Fail"] = null
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = "",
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
        ApplyQuestFields("story9", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [Story9AFFCondId] = goalText,
                [Story9StartedNoteId + " questNoteText"] = noteStarted
            }, new Dictionary<string, string>
            {
                ["name"] = "拯救她",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest9 拯救她");
    }

    // 章节一目标7 等待醒来：q19 后开启，AFF 寻找不存在物品，连载永不完成（章节一保持 Started）
    private void CreateStoryQuest10()
    {
        string q = QuestStory10Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story10",
            "在Jaeger的帮助下，你成功让Aster宁静下来了，她到底经历过什么？此前她要你不再开枪的请求，是否是为了避免这种情况的发生？\n你不能再看着这一切熟视无睹了，Aster过去的身世在你面前已经越来越清晰，继续假装什么都不知道或许只会让她受到更大的伤害，等到她醒过来，就向她坦白一切吧。",
            "");
        string goalText = "等待Aster醒过来，在合适的时机向她询问过去的身世。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(Story10AFSCondId, 0, QuestStory9Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    // 阶段7：完成 q28 对话后翻篇
                    QuestStatusCondition(Story10PlaceholderCondId, 0, Quest28Id, QuestStatusEnum.Success)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = Story10StartedNoteId,
                ["Success"] = null,
                ["Fail"] = null
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = "",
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
        ApplyQuestFields("story10", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [Story10PlaceholderCondId] = goalText,
                [Story10StartedNoteId + " questNoteText"] = noteStarted
            }, new Dictionary<string, string>
            {
                ["name"] = "等待醒来",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest10 等待醒来（连载）");
    }

    // ==================== 章节二「第一及最后一位继承者」（q14 完成后开启） ====================

    private void CreateQuestChapter2Framework()
    {
        // 章节二容器：instantComplete，AFF 列出阶段1（目前仅 1 个连载阶段）。
        Quest chapter = new Quest
        {
            Id = new MongoId(QuestChapter2Id),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>(),
                AvailableForFinish = new List<QuestCondition>
                {
                    QuestStatusCondition(HeirChapterAFFCondId, 0, QuestStory6Id, QuestStatusEnum.Success),
                    QuestStatusCondition(HeirChapterAFF7CondId, 1, QuestStory7Id, QuestStatusEnum.Success),
                    QuestStatusCondition(HeirChapterAFF8CondId, 2, QuestStory8Id, QuestStatusEnum.Success),
                    QuestStatusCondition(W[24], 3, QuestStory11Id, QuestStatusEnum.Success),
                    // v2.35：阶段5-7（story13/14/15）
                    QuestStatusCondition(Z[1], 4, QuestStory13Id, QuestStatusEnum.Success),
                    QuestStatusCondition(Z[2], 5, QuestStory14Id, QuestStatusEnum.Success),
                    // 阶段7（新增，story16）：和Aster谈谈（任一结局分支完成后完成）；插在 story14 与 story15 之间，
                    // 章节内最后一个任务仍是列表末位的 story15（阶段8），FinalStepDone 不再误落中段 story11
                    QuestStatusCondition(Z[30], 6, QuestStory16Id, QuestStatusEnum.Success),
                    QuestStatusCondition(Z[3], 7, QuestStory15Id, QuestStatusEnum.Success)
                },
                Fail = new List<QuestCondition>()
            },
            Description = QuestChapter2Id + " description",
            FailMessageText = "",
            Name = QuestChapter2Id + " name",
            Note = QuestChapter2Id + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            // 章节横幅（banner）= Irina.png；故事章节图标（100x100）= chapter_icon_irina.png
            Image = "/files/quest/icon/aster/irina",
            Icon = Chapter2IconPath,
            Type = QuestTypeEnum.Completion,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            StartedMessageText = "",
            SuccessMessageText = "",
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
        CreateQuestResult chapterResult = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = chapter,
            Locales = QuestLocales(QuestChapter2Id, new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = "第一及最后一位继承者",
                ["description"] = "",
                ["note"] = "",
                ["startedMessageText"] = "",
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(chapterResult, "QuestChapter2 第一及最后一位继承者");

        // 隐藏 starter2：q14 完成即 instantComplete；章节二一旦 Started，starter 自动 Fail。
        Quest starter = new Quest
        {
            Id = new MongoId(QuestStarter2Id),
            CanShowNotificationsInGame = false,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(HeirStarterAFSCondId, 0, Quest14Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    QuestStatusCondition(HeirStarterAFFCondId, 0, Quest14Id, QuestStatusEnum.Success)
                },
                Fail = new List<QuestCondition>
                {
                    QuestStatusCondition(HeirStarterFailCondId, 0, QuestChapter2Id, QuestStatusEnum.Started)
                }
            },
            Description = QuestStarter2Id + " description",
            FailMessageText = "",
            Name = QuestStarter2Id + " name",
            Note = QuestStarter2Id + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = QuestTypeEnum.Discover,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = true,
            StartedMessageText = "",
            SuccessMessageText = "",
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
        CreateQuestResult starterResult = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = starter,
            Locales = QuestLocales(QuestStarter2Id, new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = "Aster 篇章·继承者",
                ["description"] = "",
                ["note"] = "完成 Aster 的线索（14）后开启篇章",
                ["startedMessageText"] = "",
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(starterResult, "QuestStarter2 继承者");

        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story6StartedNoteId,
            ChapterId = QuestChapter2Id,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story7StartedNoteId,
            ChapterId = QuestChapter2Id,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story8StartedNoteId,
            ChapterId = QuestChapter2Id,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story11StartedNoteId,
            ChapterId = QuestChapter2Id,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        // v2.35：阶段5-7 章节笔记
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story13StartedNoteId,
            ChapterId = QuestChapter2Id,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story14StartedNoteId,
            ChapterId = QuestChapter2Id,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story15StartedNoteId,
            ChapterId = QuestChapter2Id,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _templateTable.MainQuestNotes.Add(new MainQuestNotes
        {
            Id = Story15SuccessNoteId,
            ChapterId = QuestChapter2Id,
            Links = new QuestChapterLinks(),
            ConditionIds = new List<string>()
        });
        _globalTable.Configuration.QuestSettings.Chapters.Add(new QuestChapter
        {
            ChapterId = QuestChapter2Id
        });
        _logger.Info("[Aster] Heir chapter registered (4 stages): " + QuestChapter2Id + " (starter: " + QuestStarter2Id + ")");
    }

    private void CreateStoryQuest6()
    {
        string q = QuestStory6Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story6",
            "你和Aster终于找到了第一个可靠的线索，一副被大口径子弹贯穿的防弹衣，在塔科夫里使用.50子弹的人少之又少，或许你连一个都没有遇见过。而伊琳娜，这位Aster口中的芭蕾舞者，不知何故在出门时会带着沙漠之鹰搜索物资。\n这条线索可以让你推断出许多信息，好消息是，伊琳娜或许还活着，而坏消息则是，她的处境或许十分危险。\n时间是最宝贵的资源，只有尽快找到伊琳娜，你才能将那些不可预测的悲剧全部都扼杀在摇篮里。",
            "");
        string goalText = "在中心区搜查，找到可能指向伊琳娜所在的线索。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(HeirStory6AFSCondId, 0, QuestStarter2Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    // 阶段1 完成条件：q14.5 完成后翻篇（原连载占位废弃）
                    QuestStatusCondition(HeirStory6AFFCondId, 0, Quest145Id, QuestStatusEnum.Success)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = LocGroundZero,
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = Story6StartedNoteId,
                ["Success"] = null,
                ["Fail"] = null
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = "",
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
        ApplyQuestFields("story6", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [HeirStory6AFFCondId] = goalText,
                [Story6StartedNoteId + " questNoteText"] = noteStarted
            }, new Dictionary<string, string>
            {
                ["name"] = "可靠的线索",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest6 可靠的线索（阶段1）");
    }

    // 章节二阶段2：q14.5 完成后开启，q17 完成后翻篇
    private void CreateStoryQuest7()
    {
        string q = QuestStory7Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story7",
            "线索再一次中断了，无论那颗子弹到底是属于谁、被谁射出、又是什么时候贯穿那副防弹衣的，都已经不再重要，因为你无法确认这就是伊琳娜留下的痕迹，也无法通过这些丝缕的线索一步步追踪下去定位到一个坐标。尽管最终一无所获，但Aster持续了十数个小时的搜索还是让你确认了一件事情——\n伊琳娜和她的关系，绝对不只是一个简单的友人就可以概括的。",
            "");
        string goalText = "继续寻找可能指向伊琳娜所在的线索。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(HeirStory7AFSCondId, 0, QuestStory6Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    // 在森林锯木厂小屋找到整洁的老旧字条（拾取即翻篇，FiR=false）
                    FindItemCondition(HeirStory7AFFCondId, 0, AsterOldLetterTpl, 1.0, false)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = LocWoods,
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = Story7StartedNoteId,
                ["Success"] = null,
                ["Fail"] = null
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = "",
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
        ApplyQuestFields("story7", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [HeirStory7AFFCondId] = goalText,
                [Story7StartedNoteId + " questNoteText"] = noteStarted
            }, new Dictionary<string, string>
            {
                ["name"] = "中断的线索",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest7 中断的线索（阶段2）");
    }

    // 章节二阶段3：q17 完成后开启，连载永不完成（占位找不存在物品），章节容器保持 Started
    private void CreateStoryQuest8()
    {
        string q = QuestStory8Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story8",
            "你找到了一张字条，一份信物，上面写着伊琳娜托付给Aster的话语。\n文字的力量是无声的。你甚至不需要去完全理解她们的过去，就能够理解这段文字的重量，伊琳娜将这张字条藏匿在了这里，为了什么？求救，绝望，亦或是对Aster的请求？\n这是一份分量相当重的线索，是时候和Aster坦白一切了，交给她这张纸条，聆听她的回复吧。",
            "");
        string goalText = "找时间和Aster谈谈关于这段文字的事情";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(HeirStory8AFSCondId, 0, QuestStory7Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    // 阶段3：完成 q28 对话后翻篇
                    QuestStatusCondition(HeirStory8PlaceholderCondId, 0, Quest28Id, QuestStatusEnum.Success)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = Story8StartedNoteId,
                ["Success"] = null,
                ["Fail"] = null
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = "",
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
        ApplyQuestFields("story8", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [HeirStory8PlaceholderCondId] = goalText,
                [Story8StartedNoteId + " questNoteText"] = noteStarted
            }, new Dictionary<string, string>
            {
                ["name"] = "森林的线索",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest8 森林的线索（阶段3，连载）");
    }

    // 第二章阶段4 跟随Aster：阶段3（q28）后开启，连载永不完成，章节二保持 Started
    private void CreateStoryQuest11()
    {
        string q = QuestStory11Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story11",
            "Aster希望你不再去担心伊琳娜的事情。在她眼中，伊琳娜似乎无比强大，一个能够带着她在塔科夫存活了这么久的人，或许确实不需要他人的担忧，你要放弃对她的寻找吗？",
            "");
        string goalText = "暂时搁置寻找伊琳娜的想法，跟随Aster的脚步前进。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(W[19], 0, QuestStory8Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    // v2.35：阶段4 完成条件 = 接取 q35（原"寻找不存在物品永不完成"占位废弃）
                    QuestStatusCondition(Z[0], 0, Quest35Id, QuestStatusEnum.Started)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = Story11StartedNoteId,
                ["Success"] = null,
                ["Fail"] = null
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = "",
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
        ApplyQuestFields("story11", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [Z[0]] = goalText,
                [Story11StartedNoteId + " questNoteText"] = noteStarted
            }, new Dictionary<string, string>
            {
                ["name"] = "跟随Aster",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest11 跟随Aster（阶段4，连载）");
    }

    // 第一章阶段8 迷宫的答案：阶段7（q28）后开启，找到实验员笔记翻篇，第一章容器 Success 结束
    private void CreateStoryQuest12()
    {
        string q = QuestStory12Id;
        (string noteStarted, string noteSuccess) = ResolveChapterNotes("story12",
            "Aster依旧没有向你坦白，她或许有着只属于她的难言之隐，但她给出了你一条可以了解她的道路。\n前往海岸线疗养院的地下寻找答案吧，无论是好奇、同情、又或者是想要帮助她的决意，这些东西都支撑着你走到了现在，继续前进吧？",
            "你找到了Aster过去的答案，多年以前，Aster曾经是一个人体改造项目中唯一的零号实验体。泰拉集团这种非人的行径到底持续了多少年？在这期间又有多少和她一样的人承受了不应承受的苦难？\n找到答案，又或者就此离开，一切选择的权力此刻全部都落到了你的手里。");
        string goalText = "前往“迷宫”寻找答案。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(W[21], 0, QuestStory10Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    FindItemCondition(W[22], 0, AsterResearcherNoteTpl, 1.0, false)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = LocLabyrinth,
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = true,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = false,
            Notes = new Dictionary<string, object?>
            {
                ["Started"] = Story12StartedNoteId,
                ["Success"] = Story12SuccessNoteId,
                ["Fail"] = null
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = "",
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
        ApplyQuestFields("story12", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [W[22]] = goalText,
                [Story12StartedNoteId + " questNoteText"] = noteStarted,
                [Story12SuccessNoteId + " questNoteText"] = noteSuccess
            }, new Dictionary<string, string>
            {
                ["name"] = "迷宫的答案",
                ["description"] = noteStarted,
                ["note"] = goalText,
                ["startedMessageText"] = noteStarted,
                ["successMessageText"] = "",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = ""
            })
        });
        LogQuestResult(result, "StoryQuest12 迷宫的答案（阶段8，章节完成）");
    }

    // ==================== 商人「访问」对话（测试占位：Aster 不在） ====================

    private static readonly string[] DialogueLangs =
    {
        "ch", "cz", "en", "fr", "ge", "hu", "it", "jp", "kr", "pl",
        "po", "sk", "es", "es-mx", "tu", "ru", "ro", "vi", "in", "th"
    };

    private static TraderDialogTrigger DialogVarTrigger(string varId, int value)
    {
        return new TraderDialogTrigger
        {
            Type = "MainLogicalGroup",
            Conditions = new List<TraderDialogConditionGroup>
            {
                new TraderDialogConditionGroup
                {
                    Type = "LogicalSubGroup",
                    Conditions = new List<TraderDialogCondition>
                    {
                        new TraderDialogVariableValueCondition
                        {
                            Type = "VariableValue",
                            VariableId = new MongoId(varId),
                            Value = value,
                            Operator = "=="
                        }
                    }
                }
            }
        };
    }

    private static TraderDialogAnimationData DialogAnim(string subtitleId)
    {
        return new TraderDialogAnimationData
        {
            Animations = new List<TraderDialogAnimation>(),
            SecondaryAnimations = new List<TraderDialogAnimation>(),
            LipSyncs = new List<TraderDialogLipSync>(),
            Subtitles = new List<TraderDialogSubtitle>
            {
                new TraderDialogSubtitle
                {
                    Id = new MongoId(subtitleId),
                    Start = 0,
                    End = 1
                }
            },
            Media = new TraderDialogMedia()
        };
    }

    // ---- 访问对话辅助（三选项：闲聊/商店/任务/离开）----
    private static TraderDialogAction ActSetVar(string id, string varId, int val)
    {
        return new TraderDialogAction
        {
            Id = new MongoId(id),
            Type = "SetVariable",
            VariableId = new MongoId(varId),
            Value = new StringOrInt(val),
            SaveScope = "Dialogue"
        };
    }

    private static TraderDialogAction ActShop(string id)
    {
        return new TraderDialogAction { Id = new MongoId(id), Type = "TradingScreenAction", NeedNotification = false };
    }

    private static TraderDialogAction ActQuest(string id)
    {
        return new TraderDialogAction { Id = new MongoId(id), Type = "QuestsScreenAction", NeedNotification = false };
    }

    private static TraderDialogAction ActQuit(string id)
    {
        return new TraderDialogAction { Id = new MongoId(id), Type = "QuitAction", NeedNotification = false };
    }

    // 对话中接取任务（原版对话任务用法，needNotification=true）
    private static TraderDialogAction ActAcceptQuest(string id, string questId)
    {
        return new TraderDialogAction { Id = new MongoId(id), Type = "AcceptQuest", QuestId = new MongoId(questId), NeedNotification = true };
    }

    // 对话中写 Profile 持久变量（GlobalVariableValue 前置/完成条件读取）
    private static TraderDialogAction ActSetVarProfile(string id, string varId, int val)
    {
        return new TraderDialogAction { Id = new MongoId(id), Type = "SetVariable", VariableId = new MongoId(varId), Value = new StringOrInt(val), SaveScope = "Profile" };
    }

    // 对话中跳到另一个对话节点（主菜单 -> q26 苏醒对话）
    private static TraderDialogAction ActSwitchDialog(string id, string dialogId, string splitterNodeId)
    {
        return new TraderDialogAction { Id = new MongoId(id), Type = "SwitchDialog", DialogId = new MongoId(dialogId), SplitterNodeId = new MongoId(splitterNodeId), NeedNotification = false };
    }

    // state=变量值；hasNewQuests 非空时叠加 HasNewQuests 条件（任务分支有/无任务）
    private static TraderDialogTrigger DialogTrigger(string varId, int value, bool? hasNewQuests)
    {
        var conds = new List<TraderDialogCondition>
        {
            new TraderDialogVariableValueCondition
            {
                Type = "VariableValue",
                VariableId = new MongoId(varId),
                Value = value,
                Operator = "=="
            }
        };
        if (hasNewQuests.HasValue)
        {
            conds.Add(new TraderDialogHasNewQuestsCondition
            {
                Type = "HasNewQuests",
                TraderId = new MongoId(TraderId),
                Value = hasNewQuests.Value
            });
        }
        return new TraderDialogTrigger
        {
            Type = "MainLogicalGroup",
            Conditions = new List<TraderDialogConditionGroup>
            {
                new TraderDialogConditionGroup
                {
                    Type = "LogicalSubGroup",
                    Conditions = conds
                }
            }
        };
    }

    private static void AddPlayerButton(List<TraderDialogLine> lines, Dictionary<MongoId, string> loc,
        string lineId, string subId, string icon, string text, string root, int target, string actId)
    {
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(lineId),
            DialogSide = "Player",
            IconType = icon,
            ConfirmationKey = null,
            AnimationData = DialogAnim(subId),
            Actions = new List<TraderDialogAction> { ActSetVar(actId, root, target) },
            Trigger = DialogVarTrigger(root, 2),
            TraderId = null
        });
        loc[new MongoId(subId)] = text;
    }

    private static void AddNpcReply(List<TraderDialogLine> lines, Dictionary<MongoId, string> loc,
        string lineId, string subId, string text, string root, int state,
        List<TraderDialogAction> actions, bool? hasNewQuests)
    {
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(lineId),
            DialogSide = "Npc",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = DialogAnim(subId),
            Actions = actions,
            Trigger = DialogTrigger(root, state, hasNewQuests),
            TraderId = new MongoId(TraderId)
        });
        loc[new MongoId(subId)] = text;
    }

    // v3.5：闲聊任务自动入口——主菜单 state 0 且任务处于可接(1)/已接未走完(2)时，自动 SwitchDialog 进该对话。
    // v4.10.0：questStatuses 可指定任务状态集（q14.22 传 {1,2,3}：完成条件已达成(3)的瞬间也允许进入走完）。
    private static void AddAutoEntry(List<TraderDialogLine> lines, Dictionary<MongoId, string> loc,
        string root, string lineId, string animId, string actionId, string[] qa, string questId, int[]? questStatuses = null)
    {
        int[] statuses = questStatuses ?? new[] { 1, 2 };
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(lineId),
            DialogSide = "Npc",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = DialogAnim(animId),
            Actions = new List<TraderDialogAction> { ActSwitchDialog(actionId, qa[0], qa[1]) },
            Trigger = new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup
                    {
                        Type = "LogicalSubGroup",
                        Conditions = new List<TraderDialogCondition>
                        {
                            new TraderDialogVariableValueCondition
                            {
                                Type = "VariableValue",
                                VariableId = new MongoId(root),
                                Value = 0,
                                Operator = "=="
                            },
                            new TraderDialogQuestStatusCondition
                            {
                                Type = "QuestStatus",
                                QuestId = new MongoId(questId),
                                Status = new List<StringOrInt>(statuses.Select(s => new StringOrInt(s)))
                            }
                        }
                    }
                }
            },
            TraderId = new MongoId(TraderId)
        });
        loc[new MongoId(animId)] = "···";
    }

    private void CreateVisitDialogue()
    {
        string root = H[0]; // 对话元素 id 与主状态变量 MainVariable

        var lines = new List<TraderDialogLine>();
        var loc = new Dictionary<MongoId, string>();
        var origins = new Dictionary<MongoId, string>(); // v4.2.0：fields.<名称> 来源，供语言覆盖

        // 状态机：0=开场 -> 2=主菜单；4=闲聊回复；5=商店；6=任务判定；离开直接 QuitAction
        // 开场 NPC（state 0）：q26 苏醒可接(AvailableForStart)时，照原版 InLobby 机制自动 SwitchDialog 进 q26 对话。
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(T[11]),
            DialogSide = "Npc",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = DialogAnim(T[12]),
            Actions = new List<TraderDialogAction> { ActSwitchDialog(T[13], S[0], S[1]) },
            Trigger = new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup
                    {
                        Type = "LogicalSubGroup",
                        Conditions = new List<TraderDialogCondition>
                        {
                            new TraderDialogVariableValueCondition
                            {
                                Type = "VariableValue",
                                VariableId = new MongoId(root),
                                Value = 0,
                                Operator = "=="
                            },
                            new TraderDialogQuestStatusCondition
                            {
                                Type = "QuestStatus",
                                QuestId = new MongoId(Quest26Id),
                                Status = new List<StringOrInt> { new StringOrInt(1), new StringOrInt(2) }
                            }
                        }
                    }
                }
            },
            TraderId = new MongoId(TraderId)
        });
        loc[new MongoId(T[12])] = "···";

        // q28 字条可接(AvailableForStart)或已接未走完时，自动 SwitchDialog 进 q28 对话
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(T[14]),
            DialogSide = "Npc",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = DialogAnim(T[15]),
            Actions = new List<TraderDialogAction> { ActSwitchDialog(H[31], U[0], U[1]) },
            Trigger = new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup
                    {
                        Type = "LogicalSubGroup",
                        Conditions = new List<TraderDialogCondition>
                        {
                            new TraderDialogVariableValueCondition
                            {
                                Type = "VariableValue",
                                VariableId = new MongoId(root),
                                Value = 0,
                                Operator = "=="
                            },
                            new TraderDialogQuestStatusCondition
                            {
                                Type = "QuestStatus",
                                QuestId = new MongoId(Quest28Id),
                                Status = new List<StringOrInt> { new StringOrInt(1), new StringOrInt(2) }
                            }
                        }
                    }
                }
            },
            TraderId = new MongoId(TraderId)
        });
        loc[new MongoId(T[15])] = "···";


        // v2.35：q33 尾声对话可接(AvailableForStart)或已接未走完时，自动 SwitchDialog 进 q33 对话
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(DA[3]),
            DialogSide = "Npc",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = DialogAnim(DA[4]),
            Actions = new List<TraderDialogAction> { ActSwitchDialog(DA[5], QA33[0], QA33[1]) },
            Trigger = new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup
                    {
                        Type = "LogicalSubGroup",
                        Conditions = new List<TraderDialogCondition>
                        {
                            new TraderDialogVariableValueCondition
                            {
                                Type = "VariableValue",
                                VariableId = new MongoId(root),
                                Value = 0,
                                Operator = "=="
                            },
                            new TraderDialogQuestStatusCondition
                            {
                                Type = "QuestStatus",
                                QuestId = new MongoId(Quest33Id),
                                Status = new List<StringOrInt> { new StringOrInt(1), new StringOrInt(2) }
                            }
                        }
                    }
                }
            },
            TraderId = new MongoId(TraderId)
        });
        loc[new MongoId(DA[4])] = "···";

        // v2.35：q36 离合诗可接/进行中时自动进入
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(DA[6]),
            DialogSide = "Npc",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = DialogAnim(DA[7]),
            Actions = new List<TraderDialogAction> { ActSwitchDialog(DA[8], QA36[0], QA36[1]) },
            Trigger = new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup
                    {
                        Type = "LogicalSubGroup",
                        Conditions = new List<TraderDialogCondition>
                        {
                            new TraderDialogVariableValueCondition
                            {
                                Type = "VariableValue",
                                VariableId = new MongoId(root),
                                Value = 0,
                                Operator = "=="
                            },
                            new TraderDialogQuestStatusCondition
                            {
                                Type = "QuestStatus",
                                QuestId = new MongoId(Quest36Id),
                                Status = new List<StringOrInt> { new StringOrInt(1), new StringOrInt(2) }
                            }
                        }
                    }
                }
            },
            TraderId = new MongoId(TraderId)
        });
        loc[new MongoId(DA[7])] = "···";

        // v2.35：q38 可接/进行中时自动进入
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(DA[9]),
            DialogSide = "Npc",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = DialogAnim(DA[10]),
            Actions = new List<TraderDialogAction> { ActSwitchDialog(DA[11], QA38[0], QA38[1]) },
            Trigger = new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup
                    {
                        Type = "LogicalSubGroup",
                        Conditions = new List<TraderDialogCondition>
                        {
                            new TraderDialogVariableValueCondition
                            {
                                Type = "VariableValue",
                                VariableId = new MongoId(root),
                                Value = 0,
                                Operator = "=="
                            },
                            new TraderDialogQuestStatusCondition
                            {
                                Type = "QuestStatus",
                                QuestId = new MongoId(Quest38Id),
                                Status = new List<StringOrInt> { new StringOrInt(1), new StringOrInt(2) }
                            }
                        }
                    }
                }
            },
            TraderId = new MongoId(TraderId)
        });
        loc[new MongoId(DA[10])] = "···";

        // v2.37：q40 春日对话可接(AvailableForStart)或已接未走完时，自动 SwitchDialog 进 q40 对话（独立元素 0800）
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(DA[12]),
            DialogSide = "Npc",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = DialogAnim(DA[13]),
            Actions = new List<TraderDialogAction> { ActSwitchDialog(DA[14], QA40[0], QA40[1]) },
            Trigger = new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup
                    {
                        Type = "LogicalSubGroup",
                        Conditions = new List<TraderDialogCondition>
                        {
                            new TraderDialogVariableValueCondition
                            {
                                Type = "VariableValue",
                                VariableId = new MongoId(root),
                                Value = 0,
                                Operator = "=="
                            },
                            new TraderDialogQuestStatusCondition
                            {
                                Type = "QuestStatus",
                                QuestId = new MongoId(Quest40Id),
                                Status = new List<StringOrInt> { new StringOrInt(1), new StringOrInt(2) }
                            }
                        }
                    }
                }
            },
            TraderId = new MongoId(TraderId)
        });
        loc[new MongoId(DA[13])] = "···";

        // v3.3：q45 借住对话可接(AvailableForStart)或已接未走完时，自动 SwitchDialog 进 q45 对话（独立元素 0900）
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(DA[15]),
            DialogSide = "Npc",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = DialogAnim(DA[16]),
            Actions = new List<TraderDialogAction> { ActSwitchDialog(DA[17], QA45[0], QA45[1]) },
            Trigger = new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup
                    {
                        Type = "LogicalSubGroup",
                        Conditions = new List<TraderDialogCondition>
                        {
                            new TraderDialogVariableValueCondition
                            {
                                Type = "VariableValue",
                                VariableId = new MongoId(root),
                                Value = 0,
                                Operator = "=="
                            },
                            new TraderDialogQuestStatusCondition
                            {
                                Type = "QuestStatus",
                                QuestId = new MongoId(Quest45Id),
                                Status = new List<StringOrInt> { new StringOrInt(1), new StringOrInt(2) }
                            }
                        }
                    }
                }
            },
            TraderId = new MongoId(TraderId)
        });
        loc[new MongoId(DA[16])] = "···";

        // v3.5：q55/q88/q99 闲聊任务自动入口（DA[18]..DA[26] 独立元素）
        AddAutoEntry(lines, loc, root, DA[18], DA[19], DA[20], QA55, Quest55Id);
        AddAutoEntry(lines, loc, root, DA[21], DA[22], DA[23], QA88, Quest88Id);
        AddAutoEntry(lines, loc, root, DA[24], DA[25], DA[26], QA99, Quest99Id);

        // v3.10.0：q134 闲聊自动入口
        AddAutoEntry(lines, loc, root, DA[27], DA[28], DA[29], QA134, Quest134Id);

        // 12.26：q1 初始 / q3 信物（隐藏对话任务，可接/已接时访问 Aster 自动进入）
        AddAutoEntry(lines, loc, root, DA[35], DA[36], DA[37], QA1, Quest1Id);
        AddAutoEntry(lines, loc, root, DA[38], DA[39], DA[40], QA3, Quest3Id);

        // v4.10.7：12.24 结局对话任务（NotDisplayed，不进任务面板；可接/已接时访问 Aster 自动进入）
        AddAutoEntry(lines, loc, root, END[0], END[1], END[2], QA250, Quest250Id);
        AddAutoEntry(lines, loc, root, END[3], END[4], END[5], QA251, Quest251Id);
        AddAutoEntry(lines, loc, root, END[6], END[7], END[8], QA252, Quest252Id);
        AddAutoEntry(lines, loc, root, END[9], END[10], END[11], QA253, Quest253Id);
        AddAutoEntry(lines, loc, root, END[12], END[13], END[14], QA263, Quest263Id);
        AddAutoEntry(lines, loc, root, END[15], END[16], END[17], QA262, Quest262Id);
        AddAutoEntry(lines, loc, root, END[18], END[19], END[20], QA260, Quest260Id);

        // v4.10.0：q14.22 闲聊——按文档（Aster新增.txt 14.22）改为「主界面对话选项进入」：
        // 原版 boreas 海报同款机制——主访问界面（state 2 主菜单）出现新的对话按钮，点击才 SwitchDialog
        // 进入 q14.22 对话；不做 v3.5 的 state 0 自动进入。按钮条件=任务状态 {1,2,3}（可接/已接/可交付），
        // 对话走完 q14.22 Success → 条件失效 → 按钮消失（文档：对话一次后就不再出现）。
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(DA[32]),
            DialogSide = "Player",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = DialogAnim(DA[33]),
            Actions = new List<TraderDialogAction> { ActSwitchDialog(DA[34], QA1422[0], QA1422[1]) },
            Trigger = new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup
                    {
                        Type = "LogicalSubGroup",
                        Conditions = new List<TraderDialogCondition>
                        {
                            new TraderDialogVariableValueCondition
                            {
                                Type = "VariableValue",
                                VariableId = new MongoId(root),
                                Value = 2,
                                Operator = "=="
                            },
                            new TraderDialogQuestStatusCondition
                            {
                                Type = "QuestStatus",
                                QuestId = new MongoId(Quest1422Id),
                                Status = new List<StringOrInt> { new StringOrInt(1), new StringOrInt(2), new StringOrInt(3) }
                            }
                        }
                    }
                }
            },
            TraderId = null
        });
        loc[new MongoId(DA[33])] = "说起来，我遇到了一个女孩子。";
        origins[new MongoId(DA[33])] = "fields.q1422Button";

        // 正常开场 NPC（state 0，q26 不可接时）：Aster”唔·······” -> 主菜单 state 2
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(H[2]),
            DialogSide = "Npc",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = DialogAnim(H[3]),
            Actions = new List<TraderDialogAction> { ActSetVar(H[4], root, 2) },
            Trigger = new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup
                    {
                        Type = "LogicalSubGroup",
                        Conditions = new List<TraderDialogCondition>
                        {
                            new TraderDialogVariableValueCondition
                            {
                                Type = "VariableValue",
                                VariableId = new MongoId(root),
                                Value = 0,
                                Operator = "=="
                            },
                            new TraderDialogQuestStatusCondition
                            {
                                Type = "QuestStatus",
                                QuestId = new MongoId(Quest26Id),
                                Status = new List<StringOrInt>
                                {
                                    new StringOrInt(0),
                                    new StringOrInt(2),
                                    new StringOrInt(3),
                                    new StringOrInt(4),
                                    new StringOrInt(5),
                                    new StringOrInt(6),
                                    new StringOrInt(7),
                                    new StringOrInt(8),
                                    new StringOrInt(9),
                                    new StringOrInt(10)
                                }
                            }
                        }
                    }
                }
            },
            TraderId = new MongoId(TraderId)
        });
        loc[new MongoId(H[3])] = "唔·······";
        origins[new MongoId(H[3])] = "fields.greeting";

        // 主菜单四个玩家按钮（state 2）—— 文本可由 tasks_config.json traderTexts 覆盖
        AddPlayerButton(lines, loc, H[5], H[6], "DialogBubble", _traderTexts.VisitChatPlayer ?? "哟。", root, 4, H[7]);
        origins[new MongoId(H[6])] = "fields.chatPlayer";
        AddPlayerButton(lines, loc, H[8], H[9], "ShoppingCart", _traderTexts.VisitShopPlayer ?? "还有存货吗？", root, 5, H[10]);
        origins[new MongoId(H[9])] = "fields.shopPlayer";
        AddPlayerButton(lines, loc, H[11], H[12], "QuestionMark", _traderTexts.VisitQuestPlayer ?? "有新线索吗？", root, 6, H[13]);
        origins[new MongoId(H[12])] = "fields.questPlayer";

        // 离开按钮（直接退出，不进状态）
        lines.Add(new TraderDialogLine
        {
            Id = new MongoId(H[14]),
            DialogSide = "Player",
            IconType = "QuitIcon",
            ConfirmationKey = null,
            AnimationData = DialogAnim(H[15]),
            Actions = new List<TraderDialogAction> { ActQuit(H[16]) },
            Trigger = DialogVarTrigger(root, 2),
            TraderId = null
        });
        loc[new MongoId(H[15])] = "离开";
        origins[new MongoId(H[15])] = "fields.leave";

        // 闲聊回复（state 4 -> 2）
        AddNpcReply(lines, loc, H[17], H[18],
            _traderTexts.VisitChatAster ?? "哼哼···哼哼哼······呜哇！你干嘛突然凑过来！····我····我在做东西呢······你不准看！",
            root, 4, new List<TraderDialogAction> { ActSetVar(H[19], root, 2) }, null);
        origins[new MongoId(H[18])] = "fields.chatAster";

        // 商店回复（state 5 -> 打开商店 -> 2）
        AddNpcReply(lines, loc, H[20], H[21],
            _traderTexts.VisitShopAster ?? "你······，哼······拿了快点走。",
            root, 5, new List<TraderDialogAction> { ActShop(H[22]), ActSetVar(H[23], root, 2) }, null);
        origins[new MongoId(H[21])] = "fields.shopAster";

        // 任务：有新任务（state 6 && HasNewQuests=true -> 打开任务列表 -> 2）
        AddNpcReply(lines, loc, H[24], H[25],
            _traderTexts.VisitQuestNew ?? "嗯·····你过来看看这个。",
            root, 6, new List<TraderDialogAction> { ActQuest(H[26]), ActSetVar(H[27], root, 2) }, true);
        origins[new MongoId(H[25])] = "fields.questNew";

        // 任务：无新任务（state 6 && HasNewQuests=false -> 2）
        AddNpcReply(lines, loc, H[28], H[29],
            _traderTexts.VisitQuestNone ?? "问来问去的（小声）········我还想问你呢！",
            root, 6, new List<TraderDialogAction> { ActSetVar(H[30], root, 2) }, false);
        origins[new MongoId(H[29])] = "fields.questNone";

        TraderDialogElement element = new TraderDialogElement
        {
            Id = new MongoId(root),
            IsStart = true,
            MainVariable = new MongoId(root),
            MainTrader = new MongoId(TraderId),
            SubTraders = new List<MongoId>(),
            StartPoints = new Dictionary<MongoId, int>
            {
                [new MongoId(H[1])] = 0
            },
            Lines = lines,
            LocalizationDictionary = new Dictionary<string, Dictionary<MongoId, string>>()
        };
        foreach (string lang in DialogueLangs)
        {
            element.LocalizationDictionary[lang] = OverlayDialogLoc("visit", loc, origins, lang);
        }

        _templateTable.Dialogue.Elements.Add(element);
        _tradersTable[TraderId].Base.MainDialogue = root;
        _logger.Info("[Aster] Visit dialogue registered: " + root);
    }

    // ==================== 对话任务（v2.37 节点图机制重做）====================
    // 六个对话任务（q26 / q28 / q33 / q36 / q38 / q40）的完整脚本存放在
    // data/dialogs_config.json（节点图格式，台词逐字转录自 Aster.txt）；DialogGraphConsts.cs 里的
    // 内嵌常量仅作 config 缺失/损坏时的回退，由 work/_gen_dialog_consts.py 从 JSON 生成，两者保持同步。
    // 旧版 BuildDialogFromSteps 的“线性步骤+标签”机制已整体废除——其两遍扫描的状态编号错位导致
    // q33/q36 分支台词丢失、选项落点错乱（带 label 的步骤整行不发射）；新编译器 BuildDialogFromGraph
    // 只做照图施工+硬校验，悬空跳转/不可达节点/缺失离开路径会在启动日志中报错。

    private void CreateQuest26Dialogue() => BuildConfiguredDialog("q26", S, Quest26Id, Quest26DoneVar, "q26");
    private void CreateQuest28Dialogue() => BuildConfiguredDialog("q28", U, Quest28Id, Quest28DoneVar, "q28");
    private void CreateQuest33Dialogue() => BuildConfiguredDialog("q33", QA33, Quest33Id, Quest33DoneVar, "q33");
    private void CreateQuest36Dialogue() => BuildConfiguredDialog("q36", QA36, Quest36Id, Quest36DoneVar, "q36");
    private void CreateQuest38Dialogue() => BuildConfiguredDialog("q38", QA38, Quest38Id, Quest38DoneVar, "q38");
    private void CreateQuest40Dialogue() => BuildConfiguredDialog("q40", QA40, Quest40Id, Quest40DoneVarId, "q40");
    private void CreateQuest250Dialogue() => BuildConfiguredDialog("q250", QA250, Quest250Id, Quest250DoneVar, "q250");
    private void CreateQuest251Dialogue() => BuildConfiguredDialog("q251", QA251, Quest251Id, Quest251DoneVar, "q251");
    private void CreateQuest252Dialogue() => BuildConfiguredDialog("q252", QA252, Quest252Id, Quest252DoneVar, "q252");
    private void CreateQuest253Dialogue() => BuildConfiguredDialog("q253", QA253, Quest253Id, Quest253DoneVar, "q253");
    private void CreateQuest263Dialogue() => BuildConfiguredDialog("q263", QA263, Quest263Id, Quest263DoneVar, "q263");
    private void CreateQuest262Dialogue() => BuildConfiguredDialog("q262", QA262, Quest262Id, Quest262DoneVar, "q262");
    private void CreateQuest260Dialogue() => BuildConfiguredDialog("q260", QA260, Quest260Id, Quest260DoneVar, "q260");
    private void CreateQuest45Dialogue() => BuildConfiguredDialog("q45", QA45, Quest45Id, Quest45DoneVar, "q45");
    private void CreateQuest55Dialogue() => BuildConfiguredDialog("q55", QA55, Quest55Id, Quest55DoneVar, "q55");
    private void CreateQuest88Dialogue() => BuildConfiguredDialog("q88", QA88, Quest88Id, Quest88DoneVar, "q88");
    private void CreateQuest99Dialogue() => BuildConfiguredDialog("q99", QA99, Quest99Id, Quest99DoneVar, "q99");

    // 依次尝试 config 与内嵌回退脚本，第一个通过硬校验的生效；全部失败则该对话不注册并留下错误日志
    private void BuildConfiguredDialog(string key, string[] pool, string questId, string doneVarId, string label)
    {
        DialogGraphConfig? fromConfig = null;
        if (_questConfig?.Dialogs != null && _questConfig.Dialogs.TryGetValue(key, out var cfgFound))
        {
            fromConfig = cfgFound;
        }
        if (fromConfig?.Start == null || fromConfig.Nodes == null || fromConfig.Nodes.Count == 0)
        {
            _logger.Error("[Aster] dialogs." + key + " 在 dialogs_config.json 中缺失或为空——该对话任务将无法进入！请在 data/dialogs_config.json 补齐。");
            return;
        }
        try
        {
            BuildDialogFromGraph(fromConfig, pool, questId, doneVarId, label, "config", key);
        }
        catch (Exception ex)
        {
            _logger.Error("[Aster] dialogs." + key + " (config) 校验失败: " + ex.Message);
        }
    }

    private DialogGraphConfig? ParseDialogGraph(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<DialogGraphConfig>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] 对话脚本 JSON 解析失败: " + ex.Message);
            return null;
        }
    }

    // ==================== q28（隐藏对话）：给 Aster 看伊琳娜字条（仅展示、不真交），透露迷宫入口；完成解锁 q29/q30 ====================
    private void CreateQuest28()
    {
        string q = Quest28Id;
        string ellipsis = "···········";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(W[6], 0, Quest27Id, QuestStatusEnum.Success),
                    // v3.7.6：额外前置——须先在锯木厂小屋找到老旧字条（story7「中断的线索」即捡字条instantComplete）
                    QuestStatusCondition(W[46], 1, QuestStory7Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    GlobalVariableCondition(W[7], 0, Quest28DoneVar, 1.0, "==")
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = QuestTypeEnum.Completion,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = true,
            DialogueId = new MongoId(U[0]),
            MailSettings = new QuestMailSettings
            {
                IsEnabled = true,
                FromTraderId = new MongoId(TraderId),
                EntryPoint = "InLobby",
                DialogueId = new MongoId(U[0]),
                DialogueTraderId = new MongoId(TraderId),
                WhileAvailableMessageText = q + " whileAvailableMessageText"
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "任务已更新。",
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
        ApplyQuestFields("q28", quest);
        Dictionary<string, Dictionary<string, string>> locales = QuestLocales(q, new Dictionary<string, string>(), new Dictionary<string, string>
        {
            ["name"] = "字条",
            ["description"] = ellipsis,
            ["note"] = " ",
            ["startedMessageText"] = ellipsis,
            ["successMessageText"] = ellipsis,
            ["failMessageText"] = "",
            ["acceptPlayerMessage"] = "",
            ["declinePlayerMessage"] = "",
            ["completePlayerMessage"] = "",
            ["changeQuestMessageText"] = "任务已更新。"
        });
        foreach (string lang in locales.Keys.ToList())
        {
            locales[lang][q + " whileAvailableMessageText"] = EllipsisFor(lang);
        }
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = locales
        });
        LogQuestResult(result, "Quest28 字条");
    }


    // ==================== q29 迷宫（v2.27：完成 q30 后开启）：初始生物识别钥匙卡，在迷宫找到实验员笔记，FiR 回藏身处提交 ====================
    private void CreateQuest29()
    {
        string q = Quest29Id;
        string qStartText = "给你这个。有了它，就可以进入那里了。\n·····还有，这张卡·····能够进入的地方不止是那里，我的·····实验员，一开始为了帮助我们设计了它，你想要用它去哪里都可以·····就算是······当做逃离这里的门票，也不会有任何问题。";
        string qSuccessText = "······";
        string goalText = "在迷宫里找到和Aster有关的笔记。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(W[8], 0, Quest30Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    FindItemCondition(W[9], 0, AsterResearcherNoteTpl, 1.0, true)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = LocLabyrinth,
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum) 0,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = false,
            SecretQuest = false,
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "任务已更新。",
            Rewards = new Dictionary<string, List<Reward>>
            {
                ["Started"] = new List<Reward>
                {
                    ItemReward(W[10], AsterBiometricKeycardTpl, 1.0)
                },
                ["Success"] = new List<Reward>
                {
                    ExpReward(W[11], 20000.0),
                    StandingReward(W[12], TraderId, 0.6)
                },
                ["Fail"] = new List<Reward>()
            },
            Status = QuestStatusEnum.AvailableForStart,
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
        ApplyQuestFields("q29", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [W[9]] = goalText
            }, new Dictionary<string, string>
            {
                ["name"] = "迷宫",
                ["description"] = qStartText,
                ["note"] = goalText,
                ["startedMessageText"] = qStartText,
                ["successMessageText"] = qSuccessText,
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = "任务已更新。"
            })
        });
        LogQuestResult(result, "Quest29 迷宫");
    }

    // ==================== q30 往日（完成 q28 后开启）：初始天桥钥匙，在街区芭蕾舞者家找空白卡片+特殊注射器，FiR 回藏身处提交；完成解锁血清/生物卡 ====================
    private void CreateQuest30()
    {
        string q = Quest30Id;
        string qStartText = "你要找的是一份笔记，是属于一个······我曾经认识的人的，在他死后，那份笔记落入了别人的手里。\n那里很危险，如果你真的想要去的话······我······我还需要你帮我去取两样东西。\n在伊琳娜原本的家里·····还存放着一张空白的卡片·····和一个特别的注射器。我可以用它们为你做两样特别的东西。\n伊琳娜原本的家在邮局上方的天桥北部，那里的楼房发生过爆炸，所以找到可能会有些困难······但是我相信你能做到的。";
        string qSuccessText = "······谢谢你。那个·····你可以，先离开一会吗？我很快就会做好的·····";
        string goalText1 = "在芭蕾舞者伊琳娜的家里找到空白的卡片。";
        string goalText2 = "在芭蕾舞者伊琳娜的家里找到注射器。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(W[13], 0, Quest28Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    FindItemCondition(W[14], 0, AsterBlankCardTpl, 1.0, false),
                    FindItemCondition(W[15], 0, AsterSpecialSyringeTpl, 1.0, false)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "5714dc692459777137212e12",
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum) 0,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = false,
            SecretQuest = false,
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "任务已更新。",
            Rewards = new Dictionary<string, List<Reward>>
            {
                ["Started"] = new List<Reward>
                {
                    ItemReward(W[16], PrimorskySkybridgeKeyTpl, 1.0)
                },
                ["Success"] = new List<Reward>
                {
                    AssortUnlockReward(AU[0], BiometricAssortId, AsterBiometricKeycardTpl),
                    AssortUnlockReward(AU[1], RejectionSerumAssortId, AsterRejectionSerumTpl),
                    AssortUnlockReward(AU[2], PureStimAssortId, AsterPureStimTpl),
                    ExpReward(W[17], 20000.0),
                    StandingReward(W[18], TraderId, 0.6)
                },
                ["Fail"] = new List<Reward>()
            },
            Status = QuestStatusEnum.AvailableForStart,
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
        ApplyQuestFields("q30", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [W[14]] = goalText1,
                [W[15]] = goalText2
            }, new Dictionary<string, string>
            {
                ["name"] = "往日",
                ["description"] = qStartText,
                ["note"] = "在芭蕾舞者伊琳娜的家里找到空白的卡片和注射器。",
                ["startedMessageText"] = qStartText,
                ["successMessageText"] = qSuccessText,
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = "任务已更新。"
            })
        });
        LogQuestResult(result, "Quest30 往日");
    }

    // ==================== q31 实验室（接取 q29 后开启）：取回零号溶剂 ====================
    private void CreateQuest31()
    {
        string q = Quest31Id;
        string qStartText = "·····我还有一个请求。是一个·····只为了我自己的请求，如果·····你愿意的话。\n我希望·····你可以进入实验室，在街区里，有一个地下入口可以到达那里，我需要你帮我取回来一样东西，上面应该写着零号······是个很普通的瓶子，你大概可以在医疗实验区找到它。\n·····我知道我已经对你要求很多了······但这个·····是我必须要拿到的东西，并且越快越好·······请帮帮我吧。";
        string qSuccessText = "（你回到了藏身处，Aster将自己裹进被子里面缩成了一团，去和她聊聊吧）";
        string goalText = "在实验室里找到Aster拜托你取回的物品。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(W[25], 0, Quest29Id, QuestStatusEnum.Started)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    FindItemCondition(W[26], 0, AsterSalineSolutionTpl, 1.0, false)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = LocLaboratory,
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum) 0,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = false,
            SecretQuest = false,
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "任务已更新。",
            Rewards = new Dictionary<string, List<Reward>>
            {
                ["Started"] = new List<Reward>(),
                ["Success"] = new List<Reward>
                {
                    ExpReward(W[27], 20000.0),
                    StandingReward(W[28], TraderId, 0.6)
                },
                ["Fail"] = new List<Reward>()
            },
            Status = QuestStatusEnum.AvailableForStart,
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
        ApplyQuestFields("q31", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [W[26]] = goalText
            }, new Dictionary<string, string>
            {
                ["name"] = "实验室",
                ["description"] = qStartText,
                ["note"] = goalText,
                ["startedMessageText"] = qStartText,
                ["successMessageText"] = qSuccessText,
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = "任务已更新。"
            })
        });
        LogQuestResult(result, "Quest31 实验室");
    }

    // 信使的信件（q34 目标，12.24 变更）：基底改为机密文件 0052（原生任务物品分类，父类 QuestItem），
    // 不做可读笔记/笔记页（用户确认：本来就没写笔记页，就应是任务物品分类）
    private void CreateMessengerLetter()
    {
        const string folder0052Tpl = "5938878586f7741b797c562f"; // 机密文件 0052
        const string questItemParentId = "6a96adbd3d3dd4f0d102a724"; // QuestItem 分类父类
        CreateItemResult result = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
        {
            ItemTplToClone = new MongoId(folder0052Tpl),
            NewId = new MongoId(MessengerLetterTpl),
            ParentId = new MongoId(questItemParentId),
            NewItemName = "item_info_note_aster_courier_letter",
            OverrideProperties = new TemplateItemProperties
            {
                CanSellOnRagfair = false,
                QuestItem = true,
                DiscardLimit = -1.0
            },
            AddToHandbook = false,
            AddToFleaPriceDb = false,
            AddToWeaponShelf = false,
            Locales = BuildItemLocales(MessengerLetterTpl, new Dictionary<string, LocaleDetails>
            {
                ["ch"] = new LocaleDetails { Name = "信使的信件", ShortName = "信件",
                    Description = "一封从信使身上截获的信件，信封上沾着已经干涸的血迹。" },
            })
        });
        if (!result.Success)
        {
            _logger.Warning("[Aster] Messenger letter creation failed: " + string.Join("; ", result.Errors));
            return;
        }
        FixClobberedProps(folder0052Tpl, MessengerLetterTpl);
        // 恢复被 FixClobberedProps 用基底覆盖掉的任务物品属性
        if (_templateTable.Items.TryGetValue(new MongoId(MessengerLetterTpl), out TemplateItem? item) && item.Properties != null)
        {
            item.Properties.QuestItem = true;
            item.Properties.CanSellOnRagfair = false;
            item.Properties.DiscardLimit = -1.0;
            item.Properties.QuestConditions = new List<QuestStatusCondition>();
            item.Properties.CompletableConditions = new List<CompletableCondition>();
        }
        ItemCreated("[Aster] Messenger letter created (0052 base, quest item): " + MessengerLetterTpl);
    }

    // 伊琳娜的项链（q35 目标，v2.36 文档更新）：克隆 prokill 项链（与 Aster 贴身项链同基底），强制任务物品
	private void CreateIrinaNecklace()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("5c1267ee86f77416ec610f72"),
			NewId = new MongoId("65a000000000000000000422"),
			ParentId = new MongoId("57864a3d24597754843f8721"),
			NewItemName = "item_barter_valuable_necklace_irina",
			OverrideProperties = new TemplateItemProperties
			{
				CanSellOnRagfair = false,
				QuestItem = true,
				DiscardLimit = -1.0
			},
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales("65a000000000000000000422", new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = "伊琳娜的项链",
					ShortName = "伊琳娜的项链",
					Description = "沾满了血液的项链，这绝对不是什么好现象。"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Irina necklace creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		FixClobberedProps("5c1267ee86f77416ec610f72", "65a000000000000000000422");
		EnforceQuestItemProps("65a000000000000000000422", "irina necklace");
	}

	private void CreateQuest33()
	{
		string text = "65a000000000000000000410";
		string value = "···········";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition>
			{
				QuestStatusCondition(Z[5], 0, "65a000000000000000000312", QuestStatusEnum.Success),
				QuestStatusCondition(Z[6], 1, "65a00000000000000000031e", QuestStatusEnum.Success)
			},
			AvailableForFinish = new List<QuestCondition> { GlobalVariableCondition(Z[4], 0, "65a000000000000000000430", 1.0, "==") },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.Completion;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = true;
		quest.DialogueId = new MongoId(QA33[0]);
		quest.MailSettings = NewLobbyInvite(QA33[0]);
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>(),
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q33", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string>(), new Dictionary<string, string>
			{
				["name"] = "解药",
				["description"] = value,
				["note"] = " ",
				["startedMessageText"] = value,
				["successMessageText"] = value,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest33 解药（对话）");
	}

	private void CreateQuest34()
	{
		string text = "65a000000000000000000411";
		string value = "哟，老弟，好久不见。之前你托我找的那个人，最近总算是有了点消息，我手下说有几个人说是看见她的去向了，但那几个人硬要写个纸条去工厂一手交钱一手交货，结果到了交货时间，这群王八犊子和我的信使没一点声了。\n我也不知道到底怎么回事，是有消息还是专门来骗我钱的，我也不确定，要不你去工厂看一趟？要是那群人真一点信息都不知道，怎么处置他们你来定。";
		string value2 = "死了？妈的，我就知道这群狗草的有问题。";
		string value3 = "在工厂里找到信使的信件。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition>
			{
				QuestStatusCondition(Z[5], 0, "65a000000000000000000312", QuestStatusEnum.Success),
				QuestStatusCondition(Z[6], 1, "65a00000000000000000031e", QuestStatusEnum.Success)
			},
			AvailableForFinish = new List<QuestCondition> { FindItemCondition(Z[7], 0, "65a000000000000000000421", 1.0, onlyFoundInRaid: true) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("5ac3b934156ae10c4430e83c");
		quest.Location = "55f2d3fd4bdc2d5f408b4567";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(Z[8], 8000.0),
				ItemReward(Z[9], "5449016a4bdc2d6f028b456f", 40000.0)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q34", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [Z[7]] = value3 }, new Dictionary<string, string>
			{
				["name"] = "信息",
				["description"] = value,
				["note"] = value3,
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest34 信息");
	}

	private void CreateQuest35()
	{
		string text = "65a000000000000000000412";
		string value = "唉，人是死了，倒是这信还真有点信息，上面说他们在灯塔的海边看到了她，有一堆不知道哪来的佣兵追着·······你去看看？要是找到了，这单我就给你结了。";
		string value2 = "（你继续沿着灯塔的海岸线寻找，直到你在海边遇见了一个熟悉的身影······那是Aster，但她给你的感觉已经完全不同了，注意到你的靠近，她回过头看向了你。）";
		string value3 = "沿着灯塔的海边找到伊琳娜可能留下的线索。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Z[10], 0, "65a000000000000000000411", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { FindItemCondition(Z[11], 0, "65a000000000000000000422", 1.0, onlyFoundInRaid: true) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("5ac3b934156ae10c4430e83c");
		quest.Location = "5704e4dad2720bb55b8b4567";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward> { ExpReward(Z[12], 12000.0) },
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q35", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [Z[11]] = value3 }, new Dictionary<string, string>
			{
				["name"] = "世界的灯塔",
				["description"] = value,
				["note"] = value3,
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest35 世界的灯塔");
	}

	private void CreateQuest37()
	{
		string text = "65a000000000000000000414";
		string value = "·······伊琳娜被黑色军团抓走了。我可以确认这一点，她还没有死，但如果黑色军团抓走了她·····他们一定会用自己的方式从她口中得到信息，我必须要把她救出来，黑色军团的临时行动总部在塔科夫更深的地下，我要去那里找她。\n······作为我的战友······我需要你去一趟破冰船。\n那艘船上藏着对泰拉集团来说非常棘手的东西，一旦被其他人调查到，他们一定会让黑色军团派出士兵去清理。这样你可以帮我引开很多士兵的注意力······但是也很危险，如果你········\n······我相信你一定会打败他们的。\n\n（**重要剧情节点**）\n（确保你已做足万全准备，不要让遗憾驻足于此地。）";
		string value2 = "你完成了你的使命，去看看Aster的状况吧。";
		string value3 = "在破冰船成功撤离一次。";
		string value3b = "";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Z[14], 0, "65a000000000000000000413", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> {
				CounterCondition("65a0000000000000000004b0", 0, Z[26], new List<QuestConditionCounterCondition>{ ExitStatusSub("65a0000000000000000004b1", "Survived", "Runner"), LocationSubMulti("65a0000000000000000004b2", "Icebreaker") }, 1.0)
			},
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "69af492a4819ea4ba10a69c5";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(Z[17], 80000.0),
				StandingReward(Z[18], "65a0000000000000000000a2", 1.0)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q37", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { ["65a0000000000000000004b0"] = value3 }, new Dictionary<string, string>
			{
				["name"] = "黑色军团",
				["description"] = value,
				["note"] = value3,
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest37 黑色军团");
	}

	private void CreateStoryQuest13()
	{
		string text = "65a000000000000000000416";
		string item = ResolveChapterNotes("story13", "你终于从Ragman那里得到了和伊琳娜有关的消息，一路沿着海边寻找可能的踪迹，你找到了一柄沾满了血迹的手枪，和在独自在海边一人的Aster。", "").started;
		string value = "和Aster谈谈。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition>
			{
				QuestStatusCondition(Story13PrevCondId, 0, QuestStory11Id, QuestStatusEnum.Success),
				GlobalVariableCondition(Z[20], 1, Story13GateVar, 1.0, ">=")
			},
			AvailableForFinish = new List<QuestCondition> { QuestStatusCondition(Z[21], 0, "65a000000000000000000413", QuestStatusEnum.Success) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = true;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = false;
		quest.Notes = new Dictionary<string, object>
		{
			["Started"] = "65a000000000000000000419",
			["Success"] = null,
			["Fail"] = null
		};
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = "";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>(),
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("story13", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string>
			{
				[Z[21]] = value,
				["65a000000000000000000419 questNoteText"] = item
			}, new Dictionary<string, string>
			{
				["name"] = "和Aster谈谈",
				["description"] = item,
				["note"] = value,
				["startedMessageText"] = item,
				["successMessageText"] = "",
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = ""
			})
		});
		LogQuestResult(result, "StoryQuest13 和Aster谈谈（阶段5）");
	}

	private void CreateStoryQuest14()
	{
		string text = "65a000000000000000000417";
		string item = ResolveChapterNotes("story14", "从Aster的口中，你得知了与她们两人有关的更多真相，如今，你已经接近了整个风暴的中心。前往破冰船，帮助Aster挽救伊琳娜吧。", "").started;
		string value = "击杀wedge，为Aster争取在黑色军团基地解救伊琳娜的时间。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Z[22], 0, QuestStory13Id, QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { QuestStatusCondition(Z[23], 0, "65a000000000000000000414", QuestStatusEnum.Success) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = true;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = false;
		quest.Notes = new Dictionary<string, object>
		{
			["Started"] = "65a00000000000000000041a",
			["Success"] = null,
			["Fail"] = null
		};
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = "";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>(),
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("story14", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string>
			{
				[Z[23]] = value,
				["65a00000000000000000041a questNoteText"] = item
			}, new Dictionary<string, string>
			{
				["name"] = "解救伊琳娜",
				["description"] = item,
				["note"] = value,
				["startedMessageText"] = item,
				["successMessageText"] = "",
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = ""
			})
		});
		LogQuestResult(result, "StoryQuest14 解救伊琳娜（阶段6）");
	}

	private void CreateStoryQuest15()
	{
		string text = "65a000000000000000000418";
		(string item, string itemSuccess) = ResolveChapterNotes("story15",
			"Aster和伊琳娜是第一位塔科夫的逃离者，为了击垮泰拉集团和其背后的庞大阴谋组织，她们花费了数年光阴来收集一切的真相并准备一场足以暗中毁灭无名者的战争，现在，是将一切都交付给最后一位逃离者的时候了。",
			"在经历了无数苦难之后，你终于逃离了塔科夫。但时间不会就此停下，你的故事也远远不会结束，或许在未来的某一天，你还能遇见那个熟悉的身影。");
		string value = "踏上逃离塔科夫的旅程。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Z[24], 0, QuestStory16Id, QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { CounterCondition(Z[27], 0, Z[29], new List<QuestConditionCounterCondition>
			{
				ExitStatusSub(Z[28], "Survived"),
				LocationSubMulti(Z[34], "Terminal")
			}, 1.0) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = true;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = false;
		quest.Notes = new Dictionary<string, object>
		{
			["Started"] = "65a00000000000000000041b",
			["Success"] = "65a00000000000000000041c",
			["Fail"] = null
		};
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = "";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>(),
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("story15", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string>
			{
				[Z[27]] = value,
				["65a00000000000000000041b questNoteText"] = item,
				[Story15SuccessNoteId + " questNoteText"] = itemSuccess
			}, new Dictionary<string, string>
			{
				["name"] = "踏上逃离之旅",
				["description"] = item,
				["note"] = value,
				["startedMessageText"] = item,
				["successMessageText"] = "",
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = ""
			})
		});
		LogQuestResult(result, "StoryQuest15 踏上逃离之旅（阶段8）");
	}

	// 第二章阶段7（新增）：和Aster谈谈。完成上一阶段（story14 解救伊琳娜）后开启；
	// 完成 = q38 或任一结局分支（q250~q253）完成（UnifiedBranchDoneVar==1）。本阶段无章节笔记。
	private void CreateStoryQuest16()
	{
		string text = "65a00000000000000000041d";
		string value = "和Aster谈谈。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Z[16], 0, QuestStory14Id, QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { GlobalVariableCondition(Z[25], 0, UnifiedBranchDoneVar, 1.0, "==") },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = true;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = "";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>(),
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("story16", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string>
			{
				[Z[25]] = value
			}, new Dictionary<string, string>
			{
				["name"] = "和Aster谈谈",
				["description"] = value,
				["note"] = value,
				["startedMessageText"] = value,
				["successMessageText"] = "",
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = ""
			})
		});
		LogQuestResult(result, "StoryQuest16 和Aster谈谈（阶段7）");
	}

	private void CreateQuest36()
	{
		string text = "65a000000000000000000413";
		string value = "···········";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Z[14], 0, "65a000000000000000000412", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { GlobalVariableCondition(Z[13], 0, "65a000000000000000000431", 1.0, "==") },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.Completion;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = true;
		quest.DialogueId = new MongoId(QA36[0]);
		// 对齐 q28/q45 等正常 Aster 对话任务：可接取时消息中心显示邀请
		quest.MailSettings = new QuestMailSettings
		{
			IsEnabled = true,
			FromTraderId = new MongoId("65a0000000000000000000a2"),
			EntryPoint = "InLobby",
			DialogueId = new MongoId(QA36[0]),
			DialogueTraderId = new MongoId("65a0000000000000000000a2"),
			WhileAvailableMessageText = text + " whileAvailableMessageText"
		};
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>(),
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q36", quest2);
		Dictionary<string, Dictionary<string, string>> dictionary = QuestLocales(text, new Dictionary<string, string>(), new Dictionary<string, string>
		{
			["name"] = "离合诗",
			["description"] = value,
			["note"] = " ",
			["startedMessageText"] = value,
			["successMessageText"] = value,
			["failMessageText"] = "",
			["acceptPlayerMessage"] = "",
			["declinePlayerMessage"] = "",
			["completePlayerMessage"] = "",
			["changeQuestMessageText"] = "任务已更新。"
		});
		foreach (string item in dictionary.Keys.ToList())
		{
			dictionary[item][text + " whileAvailableMessageText"] = value;
		}
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = dictionary
		});
		LogQuestResult(result, "Quest36 离合诗（对话）");
	}

	private void CreateQuest38()
	{
		string text = "65a000000000000000000415";
		string value = "···········";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition>
			{
				QuestStatusCondition(Z[14], 0, "65a000000000000000000414", QuestStatusEnum.Success),
				GlobalVariableCondition(QN[14], 0, LeafBranchVar, 0.0, "==")
			},
			AvailableForFinish = new List<QuestCondition> { GlobalVariableCondition(Z[19], 0, "65a000000000000000000432", 1.0, "==") },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.Completion;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = true;
		quest.DialogueId = new MongoId(QA38[0]);
		quest.MailSettings = NewLobbyInvite(QA38[0]);
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>(),
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q38", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string>(), new Dictionary<string, string>
			{
				["name"] = "一切的终点",
				["description"] = value,
				["note"] = " ",
				["startedMessageText"] = value,
				["successMessageText"] = value,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest38 一切的终点（对话）");
	}

    // 12.24：成就「继承者」——条件为 q40「春日」成功，完全由客户端原版成就条件判定与解锁
    private void RegisterInheritorAchievement()
    {
        try
        {
            MongoId achId = new MongoId(InheritorAchievementId);
            bool exists = _templateTable.Achievements != null && _templateTable.Achievements.Any(a => a != null && (string)a.Id == InheritorAchievementId);
            if (!exists)
            {
                Achievement ach = new Achievement
                {
                    Index = 900,
                    Id = achId,
                    ImageUrl = "/files/achievement/6a59f494033e98046303c376.png",
                    AssetPath = "",
                    Rewards = new List<Reward>(),
                    Conditions = new AchievementQuestConditionTypes
                    {
                        // 12.27：改用原生 Achievement 奖励发放（q40 春日 Success 奖励），Block 条件不参与条件评估
                        AvailableForFinish = new List<QuestCondition> { BlockCondition("65a0000000000000000004b0") },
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
                if (!_templateTable.CustomAchievements.Any(a => a != null && (string)a.Id == InheritorAchievementId))
                {
                    _templateTable.CustomAchievements.Add(ach);
                }
                foreach (string lang in DialogueLangs)
                {
                    string langCapture = lang;
                    if (_localeTable.Global.TryGetValue(lang, out LazyLoad<GlobalLocaleDictionary>? lazy) && lazy != null)
                    {
                        lazy.AddTransformer(dict =>
                        {
                            if (dict != null)
                            {
                                AchievementLocaleOverride? loc = null;
                                AsterLocaleFile? lf = GetLocaleFile(langCapture);
                                if (lf?.Achievements != null)
                                {
                                    lf.Achievements.TryGetValue(InheritorAchievementId, out loc);
                                }
                                dict[InheritorAchievementId + " name"] = LocaleTextOr(loc?.Name, "继承者");
                                dict[InheritorAchievementId + " description"] = LocaleTextOr(loc?.Description, "和Aster一起逃离塔科夫。");
                            }
                            return dict;
                        });
                    }
                }
                _logger.Info("[Aster] 成就已注册: " + InheritorAchievementId + " 继承者（完成 q40 春日）");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] RegisterInheritorAchievement 异常: " + ex.GetBaseException().Message);
        }
    }

    private void CreateEndingQuests()
    {
        CreateEndingDialogueQuest("q250", Quest250Id, Quest250DoneVar, Gate250Var, QA250[0], "新生", "无名者派来的人还在继续搜捕我们，我们现在就离开这里。", 1);
        CreateEndingDialogueQuest("q251", Quest251Id, Quest251DoneVar, Gate251Var, QA251[0], "天岚", "无名者派来的人还在继续搜捕我们，我们现在就离开这里。", 3);
        CreateEndingDialogueQuest("q252", Quest252Id, Quest252DoneVar, Gate252Var, QA252[0], "祈求", "无名者派来的人还在继续搜捕我们，我们现在就离开这里。", 5);
        CreateEndingDialogueQuest("q253", Quest253Id, Quest253DoneVar, Gate253Var, QA253[0], "破碎", "无名者派来的人还在继续搜捕我们，我们必须要离开了。", 7);
        CreateEndingDialogueQuest("q263", Quest263Id, Quest263DoneVar, Gate263Var, QA263[0], "靡靡之音", "······", 9, LeafSeductiveAchievementId, "65a0000000000000000004b7");
        CreateEndingDialogueQuest("q262", Quest262Id, Quest262DoneVar, Gate262Var, QA262[0], "繁花雨", "······她一直没有松开过你的手。", 11, LeafFlowerRainAchievementId, "65a0000000000000000004b8");
        CreateEndingDialogueQuest("q260", Quest260Id, Quest260DoneVar, Gate260Var, QA260[0], "沫染尘", "······她一直没有松开过你的手。", 13, LeafFlowerRainAchievementId, "65a0000000000000000004b9");
    }

    private void CreateEndingDialogueQuest(string key, string questId, string doneVar, string gateVar, string dialogElementId, string name, string desc, int condSlot, string? achievementId = null, string? achievementRewardId = null)
    {
        string text = questId;
        string value = desc;
        Quest quest = NewAsterQuest();
        quest.Id = new MongoId(text);
        quest.CanShowNotificationsInGame = true;
        quest.Conditions = new QuestConditionTypes
        {
            AvailableForStart = new List<QuestCondition> { GlobalVariableCondition(QN[condSlot], 0, gateVar, 1.0, "==") },
            AvailableForFinish = new List<QuestCondition> { GlobalVariableCondition(QN[condSlot + 1], 0, doneVar, 1.0, "==") },
            Fail = new List<QuestCondition>()
        };
        quest.Description = text + " description";
        quest.FailMessageText = "";
        quest.Name = text + " name";
        quest.Note = text + " note";
        quest.TraderId = new MongoId("65a0000000000000000000a2");
        quest.Location = "any";
        quest.Image = "/files/quest/icon/default.jpg";
        quest.Type = QuestTypeEnum.Completion;
        quest.IsStoryQuest = false;
        quest.IsKey = false;
        quest.Restartable = false;
        quest.InstantComplete = true;
        quest.SecretQuest = false;
        quest.NotDisplayedQuest = true;
        quest.DialogueId = new MongoId(dialogElementId);
        quest.MailSettings = NewLobbyInvite(dialogElementId);
        quest.StartedMessageText = text + " startedMessageText";
        quest.SuccessMessageText = text + " successMessageText";
        quest.AcceptPlayerMessage = "";
        quest.AcceptanceAndFinishingSource = "eft";
        quest.DeclinePlayerMessage = "";
        quest.CompletePlayerMessage = "";
        quest.ChangeQuestMessageText = "任务已更新。";
        var successRewards = new List<Reward>();
        if (!string.IsNullOrEmpty(achievementId) && !string.IsNullOrEmpty(achievementRewardId))
        {
            successRewards.Add(AchievementReward(achievementRewardId, achievementId));
        }
        quest.Rewards = new Dictionary<string, List<Reward>>
        {
            ["Started"] = new List<Reward>(),
            ["Success"] = successRewards,
            ["Fail"] = new List<Reward>()
        };
        quest.Status = QuestStatusEnum.AvailableForStart;
        quest.Side = "Pmc";
        quest.ProgressSource = "eft";
        quest.RankingModes = new List<string>();
        quest.GameModes = new List<string>();
        quest.ArenaLocations = new List<string>();
        Quest quest2 = quest;
        ApplyQuestFields(key, quest2);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest2,
            Locales = QuestLocales(text, new Dictionary<string, string>(), new Dictionary<string, string>
            {
                ["name"] = name,
                ["description"] = value,
                ["note"] = " ",
                ["startedMessageText"] = value,
                ["successMessageText"] = " ",
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = "任务已更新。"
            })
        });
        LogQuestResult(result, "Quest " + key + " " + name + "（12.24 结局对话）");
    }

    	private void CreateQuest39()
	{
		string text = "65a000000000000000000433";
		string value = "是时候做出选择了。";
		string value2 = "逃离这里吧，为了我们所有人。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { GlobalVariableCondition(QN[0], 0, UnifiedBranchDoneVar, 1.0, "==") },
			AvailableForFinish = new List<QuestCondition>(),
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward> { ItemReward(Z[46], "67c033719dacd7c19f0f9f46", 1.0) },
			["Success"] = new List<Reward>
			{
				ExpReward(Z[32], 200000.0),
				StandingReward(Z[33], "65a0000000000000000000a2", 999.0)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q39", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string>(), new Dictionary<string, string>
			{
				["name"] = "忘川归人，踏雪寻春",
				["description"] = value,
				["note"] = " ",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest39 忘川归人，踏雪寻春");
	}

	private void CreateQuest41()
	{
		string text = "65a000000000000000000436";
		string value = "···想知道我身上是怎么藏下一个哑铃的？\n······哼哼····想知道吗？帮我找点东西我就告诉你。";
		string value2 = "就是这个啦，啊，那个····要是以后找到伊琳娜了，你别告诉她哦，要是让她知道了·····我就没办法藏吃的东西了·····";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(P41[0], 0, "65a0000000000000000001bb", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition>
			{
				HandoverCondition(P41[1], 0, new List<string> { "5783c43d2459774bbe137486" }, 1.0, onlyFoundInRaid: false),
				HandoverCondition(P41[2], 1, new List<string> { "60b0f6c058e0b0481a09ad11" }, 1.0, onlyFoundInRaid: false)
			},
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(P41[3], 4000.0),
				StandingReward(P41[4], "65a0000000000000000000a2", 0.1),
				ItemReward(P41[5], "65a0000000000000000001a0", 1.0)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q41", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string>
			{
				[P41[1]] = "上交一个简易钱包",
				[P41[2]] = "上交一个wz钱包"
			}, new Dictionary<string, string>
			{
				["name"] = "暗格",
				["description"] = value,
				["note"] = "上交一个简易钱包和一个wz钱包。",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest41 暗格");
	}

	private void ResetQ41LegacyCounters()
	{
		try
		{
			if (_saveServer == null)
			{
				return;
			}
			List<string> list = new List<string>
			{
				P41[1],
				P41[2]
			};
			foreach (KeyValuePair<MongoId, SptProfile> profile in _saveServer.GetProfiles())
			{
				PmcData pmcData = profile.Value?.CharacterData?.PmcData;
				if (pmcData?.Quests == null || pmcData.TaskConditionCounters == null)
				{
					continue;
				}
				QuestStatusEnum questStatusEnum = SyncStoryNotesPatch.StatusOf(pmcData, "65a000000000000000000436");
				if (questStatusEnum < QuestStatusEnum.Started || questStatusEnum >= QuestStatusEnum.Success)
				{
					continue;
				}
				int num = 0;
				foreach (string cid in list)
				{
					foreach (MongoId item in (from kvp in pmcData.TaskConditionCounters
						where kvp.Value != null && kvp.Value.SourceId.HasValue && (string)kvp.Value.SourceId.Value == cid
						select kvp.Key).ToList())
					{
						pmcData.TaskConditionCounters.Remove(item);
						num++;
					}
				}
				if (num > 0)
				{
					_logger.Info(string.Concat(new string[5]
					{
						"[Aster] q41 上交改造：已清理存档 ",
						profile.Key,
						" 的旧拾取计数 ",
						num.ToString(),
						" 条，上交进度从零重计。"
					}));
				}
			}
		}
		catch (Exception ex)
		{
			_logger.Error("[Aster] ResetQ41LegacyCounters failed: " + ex.GetBaseException().Message);
		}
	}

	private void CreateQuest40()
	{
		string text = "65a000000000000000000434";
		string value = "···········";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			// 按文档：完成 q38「一切的终点」+ 通关终点站（story15 终点站撤离 Success）后解锁；不再依赖章节容器 Success
			AvailableForStart = new List<QuestCondition>
			{
				QuestStatusCondition(Z[39], 0, Quest38Id, QuestStatusEnum.Success),
				QuestStatusCondition(Z[31], 1, QuestStory15Id, QuestStatusEnum.Success)
			},
			AvailableForFinish = new List<QuestCondition> { GlobalVariableCondition(Z[40], 0, "65a000000000000000000435", 1.0, "==") },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.Completion;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = true;
		quest.DialogueId = new MongoId(QA40[0]);
		quest.MailSettings = NewLobbyInvite(QA40[0]);
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward> { AchievementReward("65a0000000000000000004b6", InheritorAchievementId) },
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q40", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string>(), new Dictionary<string, string>
			{
				["name"] = "春日",
				["description"] = value,
				["note"] = " ",
				["startedMessageText"] = value,
				["successMessageText"] = value,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest40 春日（对话）");
	}

	private void RegisterAsterCombatBuff()
	{
		try
		{
			_globalTable.Configuration.Health.Effects.Stimulator.Buffs["Buffs_AsterCombat"] = new List<StimulatorBuff>
			{
				new StimulatorBuff
				{
					AbsoluteValue = false,
					BuffType = "WeightLimit",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 600.0,
					SkillName = "",
					Value = 1.0
				},
				new StimulatorBuff
				{
					AbsoluteValue = false,
					BuffType = "DamageModifier",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 600.0,
					SkillName = "",
					Value = -0.2
				},
				new StimulatorBuff
				{
					AbsoluteValue = true,
					BuffType = "MaxStamina",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 600.0,
					SkillName = "",
					Value = 100.0
				},
				new StimulatorBuff
				{
					AbsoluteValue = true,
					BuffType = "StaminaRate",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 600.0,
					SkillName = "",
					Value = 10.0
				}
			};
			Detail("[Aster] Registered stimulator buff: Buffs_AsterCombat (WeightLimit +100%, DamageModifier -20%, MaxStamina +100, StaminaRate +10, 600s)");
		}
		catch (Exception ex)
		{
			_logger.Warning("[Aster] Failed to register stimulator buff Buffs_AsterCombat: " + ex.Message);
		}
	}

	private void RegisterAsterPureBuff()
	{
		try
		{
			List<StimulatorBuff> list = new List<StimulatorBuff>
			{
				new StimulatorBuff
				{
					AbsoluteValue = false,
					BuffType = "WeightLimit",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 45.0,
					SkillName = "",
					Value = 2.0
				},
				new StimulatorBuff
				{
					AbsoluteValue = true,
					BuffType = "StaminaRate",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 45.0,
					SkillName = "",
					Value = 70.0
				},
				new StimulatorBuff
				{
					AbsoluteValue = true,
					BuffType = "HealthRate",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 45.0,
					SkillName = "",
					Value = 90.0
				},
				new StimulatorBuff
				{
					AbsoluteValue = true,
					BuffType = "EnergyRate",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 45.0,
					SkillName = "",
					Value = 0.5
				},
				new StimulatorBuff
				{
					AbsoluteValue = true,
					BuffType = "HydrationRate",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 45.0,
					SkillName = "",
					Value = 0.5
				},
				new StimulatorBuff
				{
					AbsoluteValue = false,
					BuffType = "DamageModifier",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 45.0,
					SkillName = "",
					Value = -0.8
				},
				new StimulatorBuff
				{
					AbsoluteValue = true,
					BuffType = "RemoveAllBloodLosses",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 45.0,
					SkillName = "",
					Value = 0.0
				},
				new StimulatorBuff
				{
					AbsoluteValue = true,
					BuffType = "Antidote",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 45.0,
					SkillName = "",
					Value = 0.0
				},
				new StimulatorBuff
				{
					AbsoluteValue = false,
					BuffType = "Fracture",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 45.0,
					SkillName = "",
					Value = 0.0
				},
				new StimulatorBuff
				{
					AbsoluteValue = false,
					BuffType = "Pain",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 45.0,
					SkillName = "",
					Value = 0.0
				},
				new StimulatorBuff
				{
					AbsoluteValue = true,
					BuffType = "HealthRate",
					Chance = 1.0,
					Delay = 120.0,
					Duration = 300.0,
					SkillName = "",
					Value = -1.0
				}
			};
			string[] array = new string[9] { "Strength", "Endurance", "Vitality", "Health", "StressResistance", "Metabolism", "Immunity", "Perception", "RecoilControl" };
			foreach (string skillName in array)
			{
				list.Add(new StimulatorBuff
				{
					AbsoluteValue = true,
					BuffType = "SkillRate",
					Chance = 1.0,
					Delay = 1.0,
					Duration = 45.0,
					SkillName = skillName,
					Value = 30.0
				});
			}
			_globalTable.Configuration.Health.Effects.Stimulator.Buffs["Buffs_AsterPure"] = list;
			Detail("[Aster] Registered stimulator buff: Buffs_AsterPure (45s 强化 + 120s 延迟后 300s 生命恢复 -1/s)");
		}
		catch (Exception ex)
		{
			_logger.Warning("[Aster] Failed to register stimulator buff Buffs_AsterPure: " + ex.Message);
		}
	}

	private void CreateAsterCombatStim()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("5c0e531d86f7747fa23f4d42"),
			NewId = new MongoId("65a0000000000000000001ad"),
			ParentId = new MongoId("5448f3a64bdc2d60728b456a"),
			NewItemName = "item_stimulator_combat_aster",
			OverrideProperties = new TemplateItemProperties
			{
				StimulatorBuffs = "Buffs_AsterCombat",
				MaxHpResource = 6,
				MaximumNumberOfUsage = 6,
				CanSellOnRagfair = false
			},
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales("65a0000000000000000001ad", new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = "Aster的战斗针剂",
					ShortName = "战斗针剂",
					Description = "Aster专门为你制作的强效针剂，注射之后，身体里仿佛有无穷无尽的力量涌现。"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Combat stim creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		ItemCreated("[Aster] Combat stim created: " + createItemResult.ItemId);
		FixClobberedProps("5c0e531d86f7747fa23f4d42", "65a0000000000000000001ad");
		EnforceCombatStimProps();
	}

	private void EnforceCombatStimProps()
	{
		if (_templateTable.Items.TryGetValue(new MongoId("65a0000000000000000001ad"), out TemplateItem value) && value.Properties != null)
		{
			value.Properties.MaximumNumberOfUsage = 6;
			value.Properties.MaxHpResource = 6;
			value.Properties.StimulatorBuffs = "Buffs_AsterCombat";
			value.Properties.CanSellOnRagfair = false;
			value.Properties.QuestItem = false;
			ItemEnforced("[Aster] Enforced combat stim props: uses=" + value.Properties.MaximumNumberOfUsage);
		}
		else
		{
			_logger.Warning("[Aster] Cannot enforce combat stim props: template not found: 65a0000000000000000001ad");
		}
	}

	// ==================== v4.9.16 Aster的复原针剂（eTG-change 再生兴奋剂注射器基底，6 次）====================
	private void CreateAsterRestoreStim()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId(ETGChangeTpl),
			NewId = new MongoId(AsterRestoreStimTpl),
			ParentId = new MongoId(StimulatorParentId),
			NewItemName = "item_stimulator_restore_aster",
			OverrideProperties = new TemplateItemProperties
			{
				StimulatorBuffs = BuffsAsterRestore,
				MaxHpResource = 6,
				MaximumNumberOfUsage = 6,
				CanSellOnRagfair = false,
				QuestItem = false
			},
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales(AsterRestoreStimTpl, new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = "Aster的复原针剂",
					ShortName = "复原针剂",
					Description = "经过改良后，可以在短时间内快速修复损伤的针剂。"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Restore stim creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		ItemCreated("[Aster] Restore stim created: " + createItemResult.ItemId);
		FixClobberedProps(ETGChangeTpl, AsterRestoreStimTpl);
		EnforceRestoreStimProps();
	}

	private void EnforceRestoreStimProps()
	{
		if (_templateTable.Items.TryGetValue(new MongoId(AsterRestoreStimTpl), out TemplateItem? item) && item.Properties != null)
		{
			item.Properties.MaximumNumberOfUsage = 6;
			item.Properties.MaxHpResource = 6;
			item.Properties.StimulatorBuffs = BuffsAsterRestore;
			item.Properties.CanSellOnRagfair = false;
			item.Properties.QuestItem = false;
			ItemEnforced("[Aster] Enforced restore stim props: uses=" + item.Properties.MaximumNumberOfUsage);
		}
		else
		{
			_logger.Warning("[Aster] Cannot enforce restore stim props: template not found: " + AsterRestoreStimTpl);
		}
	}

	private void CreateAsterPureStim()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("5c0e531286f7747fa54205c2"),
			NewId = new MongoId("65a0000000000000000001a9"),
			ParentId = new MongoId("5448f3a64bdc2d60728b456a"),
			NewItemName = "item_stimulator_pure_aster",
			OverrideProperties = new TemplateItemProperties
			{
				StimulatorBuffs = "Buffs_AsterPure",
				CanSellOnRagfair = false,
				QuestItem = false
			},
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales("65a0000000000000000001a9", new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = "Aster的纯净针剂",
					ShortName = "纯净针剂",
					Description = "纯净到如同鲜血一般的红色针剂，拥有在绝境下起死回生的能力，善用它吧，这是Aster对你无声的请求：不要死去。"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Pure stim creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		FixClobberedProps("5c0e531286f7747fa54205c2", "65a0000000000000000001a9");
		if (_templateTable.Items.TryGetValue(new MongoId("65a0000000000000000001a9"), out TemplateItem value) && value.Properties != null)
		{
			value.Properties.StimulatorBuffs = "Buffs_AsterPure";
			value.Properties.CanSellOnRagfair = false;
			value.Properties.QuestItem = false;
		}
		ItemCreated(string.Concat("[Aster] Pure stim created: ", createItemResult.ItemId, " (buff Buffs_AsterPure)"));
	}

	private void CreateAsterPouch()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("6937eccbfd921faceb0dfecd"),
			NewId = new MongoId("65a0000000000000000001a0"),
			ParentId = new MongoId("5795f317245977243854e041"),
			NewItemName = "item_container_aster_pouch",
			OverrideProperties = new TemplateItemProperties
			{
				CanSellOnRagfair = false,
				QuestItem = false,
				Unlootable = true,
				UnlootableFromSide = new List<PlayerSideMask>
				{
					PlayerSideMask.Usec,
					PlayerSideMask.Bear,
					PlayerSideMask.Savage
				},
				UnlootableFromSlot = "ArmBand",
				InsuranceDisabled = true,
			},
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales("65a0000000000000000001a0", new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = "Aster的小包",
					ShortName = "小包",
					Description = "任何物品都可以塞进去的神奇小包，Aster没有告诉你它的原理，何必想那么多呢？"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Pouch creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		FixClobberedProps("6937eccbfd921faceb0dfecd", "65a0000000000000000001a0");
		if (_templateTable.Items.TryGetValue(new MongoId("65a0000000000000000001a0"), out TemplateItem value) && value.Properties != null)
		{
			// v4.9.4：自定义钱包命名包（aster_pouch.bundle）——根 Transform 下移后挂 ArmBand
			// 不再蹭颈部/遮挡视野；原版 wallet bundle mesh 分布局限，位置只能从 prefab 里调
			value.Properties.Prefab.Path = "aster_pouch.bundle";
			foreach (Grid item in value.Properties.Grids ?? Enumerable.Empty<Grid>())
			{
				foreach (GridFilter item2 in item.Properties?.Filters ?? Enumerable.Empty<GridFilter>())
				{
					item2.Filter.Clear();
					item2.Filter.Add(new MongoId("54009119af1c881c07000029"));
				}
			}
		}
		if (_templateTable.Items.TryGetValue(new MongoId("55d7217a4bdc2d86028b456d"), out TemplateItem value2) && value2.Properties?.Slots != null)
		{
			foreach (Slot slot in value2.Properties.Slots)
			{
				if (!(slot.Name == "ArmBand") || slot.Properties?.Filters == null)
				{
					continue;
				}
				foreach (SlotFilter filter in slot.Properties.Filters)
				{
					if (!filter.Filter.Contains(new MongoId("65a0000000000000000001a0")))
					{
						filter.Filter.Add(new MongoId("65a0000000000000000001a0"));
					}
				}
			}
		}
		Detail("[Aster] Pouch registered: 65a0000000000000000001a0 (SimpleContainer-class, 3x3 all-items, ArmBand slot patched, custom prefab aster_pouch.bundle)");
	}

	private void CreateAsterDeagleAmmo()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("6a60f36fb3d057447a095aee"),
			NewId = new MongoId("65a0000000000000000001b0"),
			ParentId = new MongoId("5485a8684bdc2da71d8b4567"),
			NewItemName = "item_ammo_50ae_aster",
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales("65a0000000000000000001b0", new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = ".50 AE FMJ Irina",
					ShortName = "FMJ Irina",
					Description = "优化了原生缺陷的强大子弹。"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Deagle special ammo creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		FixClobberedProps("6a60f36fb3d057447a095aee", "65a0000000000000000001b0");
		if (_templateTable.Items.TryGetValue(new MongoId("65a0000000000000000001b0"), out TemplateItem value) && value.Properties != null)
		{
			// 后坐力系数 -50、发热 1.5（最终值可在 items_trader.json 的 props 中覆盖）
			value.Properties.AmmoRec = -50.0;
			value.Properties.HeatFactor = 1.5;
			value.Properties.Prefab.Path = "aster_irina_50ae.bundle";
		}
		string[] array = new string[2] { "668fe5c5f35310705d02b696", "65a0000000000000000001af" };
		foreach (string hex in array)
		{
			if (!_templateTable.Items.TryGetValue(new MongoId(hex), out TemplateItem value2) || !(value2.Properties != null))
			{
				continue;
			}
			foreach (Slot item in value2.Properties.Slots ?? Enumerable.Empty<Slot>())
			{
				if (!(item.Name == "cartridges") || item.Properties?.Filters == null)
				{
					continue;
				}
				foreach (SlotFilter filter in item.Properties.Filters)
				{
					filter.Filter.Add(new MongoId("65a0000000000000000001b0"));
				}
			}
			foreach (Slot item2 in value2.Properties.Cartridges ?? Enumerable.Empty<Slot>())
			{
				if (!(item2.Name == "cartridges") || item2.Properties?.Filters == null)
				{
					continue;
				}
				foreach (SlotFilter filter2 in item2.Properties.Filters)
				{
					filter2.Filter.Add(new MongoId("65a0000000000000000001b0"));
				}
			}
		}
		if (_templateTable.Items.TryGetValue(new MongoId("669fa39b48fc9f8db6035a0c"), out TemplateItem value3) && value3.Properties?.Chambers != null)
		{
			foreach (Slot chamber in value3.Properties.Chambers)
			{
				if (!(chamber.Name == "patron_in_weapon") || chamber.Properties?.Filters == null)
				{
					continue;
				}
				foreach (SlotFilter filter3 in chamber.Properties.Filters)
				{
					filter3.Filter.Add(new MongoId("65a0000000000000000001b0"));
				}
			}
		}
		Detail("[Aster] .50AE Aster special ammo registered: 65a0000000000000000001b0 (默认 ammoRec -40, heat 1.5；items_trader.json props 可改)");
	}

	private void CreateAsterDeagleMag14()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("668fe5c5f35310705d02b696"),
			NewId = new MongoId("65a0000000000000000001af"),
			ParentId = new MongoId("5448bc234bdc2d3c308b4569"),
			NewItemName = "item_magazine_deagle_14_aster",
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales("65a0000000000000000001af", new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = "沙漠之鹰.50 AE 14发弹匣",
					ShortName = "沙鹰",
					Description = "沙漠之鹰.50ae的14发弹夹，鬼知道子弹怎么塞进去的。"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Deagle 14-round mag creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		FixClobberedProps("668fe5c5f35310705d02b696", "65a0000000000000000001af");
		if (_templateTable.Items.TryGetValue(new MongoId("65a0000000000000000001af"), out TemplateItem value) && value.Properties != null)
		{
			foreach (Slot item in value.Properties.Slots ?? Enumerable.Empty<Slot>())
			{
				if (item.Name == "cartridges")
				{
					item.MaxCount = 14.0;
				}
			}
			foreach (Slot item2 in value.Properties.Cartridges ?? Enumerable.Empty<Slot>())
			{
				if (item2.Name == "cartridges")
				{
					item2.MaxCount = 14.0;
				}
			}
			foreach (Slot item3 in value.Properties.Slots ?? Enumerable.Empty<Slot>())
			{
				if (!(item3.Name == "cartridges") || item3.Properties?.Filters == null)
				{
					continue;
				}
				foreach (SlotFilter filter in item3.Properties.Filters)
				{
					filter.Filter.Add(new MongoId("65a0000000000000000001b0"));
				}
			}
			foreach (Slot item4 in value.Properties.Cartridges ?? Enumerable.Empty<Slot>())
			{
				if (!(item4.Name == "cartridges") || item4.Properties?.Filters == null)
				{
					continue;
				}
				foreach (SlotFilter filter2 in item4.Properties.Filters)
				{
					filter2.Filter.Add(new MongoId("65a0000000000000000001b0"));
				}
			}
		}
		if (_templateTable.Items.TryGetValue(new MongoId("669fa39b48fc9f8db6035a0c"), out TemplateItem value2) && value2.Properties?.Slots != null)
		{
			foreach (Slot slot in value2.Properties.Slots)
			{
				if (!(slot.Name == "mod_magazine") || slot.Properties?.Filters == null)
				{
					continue;
				}
				foreach (SlotFilter filter3 in slot.Properties.Filters)
				{
					filter3.Filter.Add(new MongoId("65a0000000000000000001af"));
				}
			}
		}
		Detail("[Aster] Deagle 14-round mag registered: 65a0000000000000000001af (capacity 14, weapon filter patched)");
	}


	private void CreateAster50Cal()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("668fe62ac62660a5d8071446"),
			NewId = new MongoId("65a000000000000000000131"),
			ParentId = new MongoId("5485a8684bdc2da71d8b4567"),
			NewItemName = "item_ammo_aster_50cal",
			OverrideProperties = new TemplateItemProperties
			{
				CanSellOnRagfair = false,
				QuestItem = true,
				DiscardLimit = -1.0
			},
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales("65a000000000000000000131", new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = ".50口径子弹",
					ShortName = ".50",
					Description = " "
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] .50 cal creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		FixClobberedProps("668fe62ac62660a5d8071446", "65a000000000000000000131");
		EnforceQuestItemProps("65a000000000000000000131", ".50 cal");
	}

	private void CreateAsterCultAmulet()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("68da4fe6f0e86677fe06bfe4"),
			NewId = new MongoId("65a000000000000000000132"),
			ParentId = new MongoId("57864a3d24597754843f8721"),
			NewItemName = "item_aster_cult_amulet",
			OverrideProperties = new TemplateItemProperties
			{
				CanSellOnRagfair = false,
				QuestItem = true,
				DiscardLimit = -1.0
			},
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales("65a000000000000000000132", new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = "邪教徒的护身符",
					ShortName = "护身符",
					Description = "邪教徒的护身符，看起来非常诡异。"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Cult amulet creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		FixClobberedProps("68da4fe6f0e86677fe06bfe4", "65a000000000000000000132");
		EnforceQuestItemProps("65a000000000000000000132", "cult amulet");
	}

	private void CreateAsterCultAmulet2()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("68da4fe6f0e86677fe06bfe4"),
			NewId = new MongoId(AsterCultAmulet2Tpl),
			ParentId = new MongoId("57864a3d24597754843f8721"),
			NewItemName = "item_aster_cult_amulet_street2",
			OverrideProperties = new TemplateItemProperties
			{
				CanSellOnRagfair = false,
				QuestItem = true,
				DiscardLimit = -1.0
			},
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales(AsterCultAmulet2Tpl, new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = "邪教徒的护身符",
					ShortName = "护身符",
					Description = "邪教徒的护身符，看起来非常诡异。"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Cult amulet 2 creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		FixClobberedProps("68da4fe6f0e86677fe06bfe4", AsterCultAmulet2Tpl);
		EnforceQuestItemProps(AsterCultAmulet2Tpl, "cult amulet 2");
	}

	private void CreateAsterReserveCultAmulet()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("68da4fe6f0e86677fe06bfe4"),
			NewId = new MongoId(AsterReserveCultAmuletTpl),
			ParentId = new MongoId("57864a3d24597754843f8721"),
			NewItemName = "item_aster_cult_amulet_reserve",
			OverrideProperties = new TemplateItemProperties
			{
				CanSellOnRagfair = false,
				QuestItem = true,
				DiscardLimit = -1.0
			},
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales(AsterReserveCultAmuletTpl, new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = "邪教徒的护身符",
					ShortName = "护身符",
					Description = "邪教徒的护身符，看起来非常诡异。"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Reserve cult amulet creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		FixClobberedProps("68da4fe6f0e86677fe06bfe4", AsterReserveCultAmuletTpl);
		EnforceQuestItemProps(AsterReserveCultAmuletTpl, "reserve cult amulet");
	}

	private void CreateAsterReserveCultAmulet2()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("68da4fe6f0e86677fe06bfe4"),
			NewId = new MongoId(AsterReserveCultAmulet2Tpl),
			ParentId = new MongoId("57864a3d24597754843f8721"),
			NewItemName = "item_aster_cult_amulet_reserve2",
			OverrideProperties = new TemplateItemProperties
			{
				CanSellOnRagfair = false,
				QuestItem = true,
				DiscardLimit = -1.0
			},
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales(AsterReserveCultAmulet2Tpl, new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = "邪教徒的护身符",
					ShortName = "护身符",
					Description = "邪教徒的护身符，看起来非常诡异。"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Reserve cult amulet 2 creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		FixClobberedProps("68da4fe6f0e86677fe06bfe4", AsterReserveCultAmulet2Tpl);
		EnforceQuestItemProps(AsterReserveCultAmulet2Tpl, "reserve cult amulet 2");
	}

	private void CreateAsterRitualAmulet()
	{
		CreateItemResult createItemResult = _customItemService.CreateItemFromClone(new NewItemFromCloneDetails
		{
			ItemTplToClone = new MongoId("64d0b40fbe2eed70e254e2d4"),
			NewId = new MongoId("65a000000000000000000133"),
			ParentId = new MongoId("64b69b0c8f3be32ed22682f8"),
			NewItemName = "item_aster_ritual_amulet",
			OverrideProperties = new TemplateItemProperties
			{
				CanSellOnRagfair = false,
				QuestItem = false,
				DiscardLimit = -1.0,
				IsSpecialSlotOnly = true
			},
			AddToHandbook = false,
			AddToFleaPriceDb = false,
			AddToWeaponShelf = false,
			Locales = BuildItemLocales("65a000000000000000000133", new Dictionary<string, LocaleDetails>
			{
				["ch"] = new LocaleDetails
				{
					Name = "仪式用护身符",
					ShortName = "护身符",
					Description = "和伊琳娜绑定的护身符，Aster没有告诉你她是怎么附魔的，在她身上的谜团已经够多了，何必纠结这一个呢？"
				},
			})
		});
		if (!createItemResult.Success)
		{
			_logger.Warning("[Aster] Ritual amulet creation failed: " + string.Join("; ", createItemResult.Errors));
			return;
		}
		FixClobberedProps("64d0b40fbe2eed70e254e2d4", "65a000000000000000000133");
		EnforceRitualAmuletProps();
	}

	private void EnforceRitualAmuletProps()
	{
		if (_templateTable.Items.TryGetValue(new MongoId("65a000000000000000000133"), out TemplateItem value) && value.Properties != null)
		{
			value.Properties.QuestItem = false;
			value.Properties.CanSellOnRagfair = false;
			value.Properties.DiscardLimit = -1.0;
			value.Properties.IsSpecialSlotOnly = true;
			ItemEnforced("[Aster] Enforced ritual amulet props: QuestItem=false, SpecialSlotOnly=true");
		}
		else
		{
			_logger.Warning("[Aster] Cannot enforce ritual amulet props: 65a000000000000000000133");
		}
	}

	private void EnforceQuestItemProps(string tpl, string label)
	{
		if (_templateTable.Items.TryGetValue(new MongoId(tpl), out TemplateItem value) && value.Properties != null)
		{
			AsterQuestItemKeepPatch.QuestItemTpls.Add(new MongoId(tpl));
			value.Properties.QuestItem = true;
			value.Properties.CanSellOnRagfair = false;
			value.Properties.DiscardLimit = -1.0;
			ItemEnforced("[Aster] Enforced quest-item props (" + label + "): " + tpl);
		}
		else
		{
			_logger.Warning("[Aster] Cannot enforce quest-item props (" + label + "): " + tpl);
		}
	}

private void CreateQuest1()
	{
		string q = Quest1Id;
		string ellipsis = "···········";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(q);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition>(),
			AvailableForFinish = new List<QuestCondition> { GlobalVariableCondition(Q1AFFCondId, 0, Quest1DoneVar, 1.0, "==") },
			Fail = new List<QuestCondition>()
		};
		quest.Description = q + " description";
		quest.FailMessageText = "";
		quest.Name = q + " name";
		quest.Note = q + " note";
		quest.TraderId = new MongoId(TraderId);
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.Completion;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = true;
		quest.DialogueId = new MongoId(QA1[0]);
		quest.MailSettings = new QuestMailSettings
		{
			IsEnabled = true,
			FromTraderId = new MongoId(TraderId),
			EntryPoint = "InLobby",
			DialogueId = new MongoId(QA1[0]),
			DialogueTraderId = new MongoId(TraderId),
			WhileAvailableMessageText = q + " whileAvailableMessageText"
		};
		quest.StartedMessageText = q + " startedMessageText";
		quest.SuccessMessageText = q + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(Q1ExpRewardId, 8000.0),
				StandingReward(Q1StandRewardId, TraderId, 0.2),
				ItemReward(Q1RubRewardId, "5449016a4bdc2d6f028b456f", 76531.0)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		ApplyQuestFields("q1", quest);
		Dictionary<string, Dictionary<string, string>> locales = QuestLocales(q, new Dictionary<string, string>(), new Dictionary<string, string>
		{
			["name"] = "初始",
			["description"] = ellipsis,
			["note"] = " ",
			["startedMessageText"] = ellipsis,
			["successMessageText"] = ellipsis,
			["failMessageText"] = "",
			["acceptPlayerMessage"] = "",
			["declinePlayerMessage"] = "",
			["completePlayerMessage"] = "",
			["changeQuestMessageText"] = "任务已更新。"
		});
		foreach (string lang in locales.Keys.ToList())
		{
			locales[lang][q + " whileAvailableMessageText"] = ellipsis;
		}
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest,
			Locales = locales
		});
		LogQuestResult(result, "Quest1 初始");
	}

	private void CreateQuest1Dialogue()
	{
		BuildConfiguredDialog("q1", QA1, Quest1Id, Quest1DoneVar, "q1");
	}

		private void CreateQuest25()
	{
		string text = "65a0000000000000000001b3";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(C[7], 0, Quest1Id, QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { HandoverCondition(C[8], 0, new List<string> { "5449016a4bdc2d6f028b456f" }, 300000.0, onlyFoundInRaid: false) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("5ac3b934156ae10c4430e83c");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward> { ExpReward(D[9], 8000.0) },
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q25", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [C[8]] = "上交30万卢布" }, new Dictionary<string, string>
			{
				["name"] = "寻人启事",
				["description"] = "哟，老弟，······寻人启事？这人是谁，芭蕾演员？我们这可没什么人看这个······行了，我不多问，这就找人帮你打听打听，当然，工钱你出。",
				["note"] = "上交30万卢布",
				["startedMessageText"] = "哟，老弟，······寻人启事？这人是谁，芭蕾演员？我们这可没什么人看这个······行了，我不多问，这就找人帮你打听打听，当然，工钱你出。",
				["successMessageText"] = "我马上办，但你别抱太大希望，在现在的塔科夫找人，能找到一具完整的尸体就已经是万幸了。",
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest2.5 寻人启事");
	}

private void CreateQuest3()
	{
		string q = Quest3Id;
		string ellipsis = "···········";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(q);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(C[9], 0, "65a0000000000000000001b3", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { GlobalVariableCondition(Q3AFFCondId, 0, Quest3DoneVar, 1.0, "==") },
			Fail = new List<QuestCondition>()
		};
		quest.Description = q + " description";
		quest.FailMessageText = "";
		quest.Name = q + " name";
		quest.Note = q + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.Completion;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = true;
		quest.DialogueId = new MongoId(QA3[0]);
		quest.MailSettings = new QuestMailSettings
		{
			IsEnabled = true,
			FromTraderId = new MongoId("65a0000000000000000000a2"),
			EntryPoint = "InLobby",
			DialogueId = new MongoId(QA3[0]),
			DialogueTraderId = new MongoId("65a0000000000000000000a2"),
			WhileAvailableMessageText = q + " whileAvailableMessageText"
		};
		quest.StartedMessageText = q + " startedMessageText";
		quest.SuccessMessageText = q + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				DeagleReward(D[10], 0),
				DeagleReward(D[11], 1),
				DeagleReward(D[12], 2),
				DeagleReward(D[13], 3),
				DeagleReward(D[14], 4),
				DeagleReward(D[15], 5),
				ItemReward(D[16], "57e26fc7245977162a14b800", 1.0),
				ItemReward(D[17], "57e26fc7245977162a14b800", 1.0),
				ItemReward(D[18], "674d90b55704568fe60bc8f5", 1.0),
				ItemReward(D[37], "6937edb912d456a817083e82", 1.0),
				ItemReward(D[40], "573478bc24597738002c6175", 1.0),
				ItemReward(D[41], "573474f924597738002c6174", 1.0),
				ItemReward(D[42], "5c13cef886f774072e618e82", 1.0),
				ExpReward(D[19], 8000.0),
				StandingReward(D[20], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		ApplyQuestFields("q3", quest);
		Dictionary<string, Dictionary<string, string>> locales = QuestLocales(q, new Dictionary<string, string>(), new Dictionary<string, string>
		{
			["name"] = "信物",
			["description"] = ellipsis,
			["note"] = " ",
			["startedMessageText"] = ellipsis,
			["successMessageText"] = ellipsis,
			["failMessageText"] = "",
			["acceptPlayerMessage"] = "",
			["declinePlayerMessage"] = "",
			["completePlayerMessage"] = "",
			["changeQuestMessageText"] = "任务已更新。"
		});
		foreach (string lang in locales.Keys.ToList())
		{
			locales[lang][q + " whileAvailableMessageText"] = ellipsis;
		}
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest,
			Locales = locales
		});
		LogQuestResult(result, "Quest3 信物");
	}

	private void CreateQuest3Dialogue()
	{
		BuildConfiguredDialog("q3", QA3, Quest3Id, Quest3DoneVar, "q3");
	}

		private void CreateQuest4()
	{
		string text = "65a0000000000000000001b5";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(C[10], 0, "65a0000000000000000001b4", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { CounterCondition(C[11], 0, K[1], new List<QuestConditionCounterCondition> { UseItemSub(C[12], "65a0000000000000000001a1") }, 1.0) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward> { ItemReward(D[23], "65a0000000000000000001a1", 1.0) },
			["Success"] = new List<Reward>
			{
				ExpReward(D[21], 12000.0),
				StandingReward(D[22], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q4", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [C[11]] = "使用一次Aster的特制布洛芬" }, new Dictionary<string, string>
			{
				["name"] = "帮助",
				["description"] = "（Aster带你来到了街区的一家咖啡厅，这里几乎什么值钱的东西都没有）\n（给你泡了一杯咖啡之后，Aster坐在你对面犹犹豫豫的取下了脖颈上带着的项链，抬起头从上到下打量着你）\n那个······作为我现在赊账的利息······要不要和我交换信物？你只需要帮我一点小忙·····我保证我对你的帮助会更大的！\n······\n交换信物就是······两个人彼此的约定，至于具体的约定······我想要你帮我收集情报，任何情报都可以，只要能够帮助我找到伊琳娜，就算表面看起来再不相关，我也需要。作为回报，直到我找到伊琳娜之前，我都会帮你。至于怎么帮······嗯，这个给你，你先试一试，然后再告诉我你的回答吧。",
				["note"] = "使用一次Aster的特制布洛芬",
				["startedMessageText"] = "（Aster带你来到了街区的一家咖啡厅，这里几乎什么值钱的东西都没有）\n（给你泡了一杯咖啡之后，Aster坐在你对面犹犹豫豫的取下了脖颈上带着的项链，抬起头从上到下打量着你）\n那个······作为我现在赊账的利息······要不要和我交换信物？你只需要帮我一点小忙·····我保证我对你的帮助会更大的！\n······\n交换信物就是······两个人彼此的约定，至于具体的约定······我想要你帮我收集情报，任何情报都可以，只要能够帮助我找到伊琳娜，就算表面看起来再不相关，我也需要。作为回报，直到我找到伊琳娜之前，我都会帮你。至于怎么帮······嗯，这个给你，你先试一试，然后再告诉我你的回答吧。",
				["successMessageText"] = "怎么样？很厉害吧？这些东西只有我才有。所以·····要不要和我交换信物？",
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest4 帮助");
	}

	private void CreateQuest5()
	{
		string text = "65a0000000000000000001b6";
		List<string> targets = BuildBarterWhitelist();
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(C[13], 0, "65a0000000000000000001b5", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { HandoverCondition(C[14], 0, targets, 1.0, onlyFoundInRaid: true) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				AssortUnlockReward(AU[3], "65a0000000000000000001a5", "65a0000000000000000001a1"),
				ExpReward(D[24], 12000.0),
				StandingReward(D[25], "65a0000000000000000000a2", 1.0),
				ItemReward(D[26], "65a0000000000000000001a4", 1.0),
				ItemReward("65a0000000000000000005f9", AsterToffeeTpl, 1.0),
				AssortUnlockReward(AU[11], ToffeeAssortId, AsterToffeeTpl)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q5", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [C[14]] = "上交一个在战局中找到的任意贵重物品" }, new Dictionary<string, string>
			{
				["name"] = "约定",
				["description"] = "另外呢····我还可以帮你修些东西，要是丢了装备我也可以帮你找回来，挨打了的话······我身上的武器已经全都交给你了，你还是自求多福吧。我的据点就在街区里，有什么事情你可以在咖啡店里留个信号让我知道······\n你···你还没心动吗？哈····我已经没什么好说的了，现在的我就是个手无缚鸡之力的弱女子······就是碰见路边的一条野狗都会被干掉的·······\n嗯····你问信物是什么样子？信物的话·····这条项链是伊琳娜和我第一次见面的时候伊琳娜交给我的······上面的约定是永不分离，但是现在······她···她没有食言，只是离开的久了一点，也肯定不会介意我用这个来定下第二份约定的。\n至于你给我的信物······什么都可以，就算只给我一管牙膏我也会接受的······不过，有点仪式感的东西当然最好了。",
				["note"] = "上交一份信物。",
				["startedMessageText"] = "另外呢····我还可以帮你修些东西，要是丢了装备我也可以帮你找回来，挨打了的话······我身上的武器已经全都交给你了，你还是自求多福吧。我的据点就在街区里，有什么事情你可以在咖啡店里留个信号让我知道······\n你···你还没心动吗？哈····我已经没什么好说的了，现在的我就是个手无缚鸡之力的弱女子······就是碰见路边的一条野狗都会被干掉的·······\n嗯····你问信物是什么样子？信物的话·····这条项链是伊琳娜和我第一次见面的时候伊琳娜交给我的······上面的约定是永不分离，但是现在······她···她没有食言，只是离开的久了一点，也肯定不会介意我用这个来定下第二份约定的。\n至于你给我的信物······什么都可以，就算只给我一管牙膏我也会接受的······不过，有点仪式感的东西当然最好了。",
				["successMessageText"] = "···谢谢你。那么·····我们之间的约定就成立了，那个······项链······等我找到伊琳娜之后，一定要记的还给我哦，我也会把这个还给你的······\n嗯？要不要你送我回去？噗······不用啦，回头见，以后要是有事情记的来咖啡馆联系我哦。\n（Aster一拳把路边一个准备偷袭的scav打晕在了地上，然后一路蹦蹦跳跳的消失在了你的视野里。）",
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest5 约定");
	}

	private void CreateQuest6()
	{
		string text = "65a0000000000000000001b7";
		string[] array = new string[8]
		{
			C[16],
			C[55],
			C[56],
			C[57],
			C[58],
			C[59],
			C[60],
			C[61]
		};
		string[] array2 = new string[8] { "情报文件夹", "Labrys 研发记录", "TerraGroup 「蓝色文件夹」材料", "加密磁带盒", "串口硬盘", "军用闪存装置", "加密U盘", "袖珍日记" };
		List<QuestCondition> list = new List<QuestCondition>();
		Dictionary<string, string> dictionary = new Dictionary<string, string>();
		for (int i = 0; i < Quest6InfoTpls.Length; i++)
		{
			list.Add(HandoverCondition(array[i], i, new List<string> { Quest6InfoTpls[i] }, 1.0, onlyFoundInRaid: true));
			dictionary[array[i]] = "上交一份在战局中找到的" + array2[i];
		}
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(C[15], 0, "65a0000000000000000001b6", QuestStatusEnum.Success) },
			AvailableForFinish = list,
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward> { ItemReward(D[29], "65a0000000000000000001a1", 1.0) },
			["Success"] = new List<Reward>
			{
				ExpReward(D[27], 50000.0),
				StandingReward(D[28], "65a0000000000000000000a2", 4.0)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q6", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, dictionary, new Dictionary<string, string>
			{
				["name"] = "情报",
				["description"] = "既然我们已经是同一战线的了，嗯·····这些先给你，同样的，我需要情报，不管是什么都可以。找到的话，就交给我吧。",
				["note"] = "在战局中找到并分别上交以下 8 种情报各 1 份：情报文件夹、Labrys 研发记录、TerraGroup 蓝色文件夹、加密磁带盒、串口硬盘、军用闪存装置、加密U盘、袖珍日记。",
				["startedMessageText"] = "既然我们已经是同一战线的了，嗯·····这些先给你，同样的，我需要情报，不管是什么都可以。找到的话，就交给我吧。",
				["successMessageText"] = "····谢谢你。我不会让这些努力白费的。",
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest6 情报");
	}

	private void CreateQuest65()
	{
		string text = "65a0000000000000000001b9";
		string[] array = new string[10] { "TarkovStreets", "Interchange", "bigmap", "factory4_day", "Shoreline", "Lighthouse", "RezervBase", "laboratory", "Labyrinth", "Icebreaker" };
		string[] array2 = new string[10] { "街区", "立交桥", "海关", "工厂", "海岸线", "灯塔", "储备站", "实验室", "迷宫", "破冰船" };
		// 新版本工厂/实验室事件图：撤离条件同样计入对应事件图（factory_event / laboratory_event）
		Dictionary<string, string> eventVariants = new Dictionary<string, string>
		{
			["factory4_day"] = "factory_event",
			["laboratory"] = "laboratory_event"
		};
		List<QuestCondition> list = new List<QuestCondition>();
		Dictionary<string, string> dictionary = new Dictionary<string, string>();
		for (int i = 0; i < array.Length; i++)
		{
			int num = 18 + i;
			int num2 = 28 + i * 2;
			string[] locIds = eventVariants.TryGetValue(array[i], out string? eventLoc) && eventLoc != null
				? new[] { array[i], eventLoc }
				: new[] { array[i] };
			list.Add(CounterCondition(C[num], i, K[2 + i], new List<QuestConditionCounterCondition>
			{
				ExitStatusSub(C[num2], "Survived", "Runner"),
				LocationSubMulti(C[num2 + 1], locIds)
			}, 1.0));
			dictionary[C[num]] = "在" + array2[i] + "撤离一次";
		}
		list.Add(CounterCondition(R[86], 10, K[12], new List<QuestConditionCounterCondition>
		{
			ExitStatusSub(R[87], "Survived", "Runner"),
			LocationSub(R[88], "Woods")
		}, 1.0));
		dictionary[R[86]] = "在森林撤离一次";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(C[17], 0, "65a0000000000000000001b6", QuestStatusEnum.Success) },
			AvailableForFinish = list,
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>
			{
				ItemReward("65a0000000000000000005f0", AsterBiometricKeycardTpl, 1.0)
			},
			["Success"] = new List<Reward>
			{
				ExpReward(D[30], 50000.0),
				StandingReward(D[31], "65a0000000000000000000a2", 2.0)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q65", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, dictionary, new Dictionary<string, string>
			{
				["name"] = "全境封锁",
				["description"] = "又见面了。我知道你很忙，但如果你还有多余的精力，就请多帮我四处留意一下可能和伊琳娜有关的线索，我不确定她到底去了哪里······所以哪里都有可能。",
				["note"] = "在全地点撤离一次",
				["startedMessageText"] = "又见面了。我知道你很忙，但如果你还有多余的精力，就请多帮我四处留意一下可能和伊琳娜有关的线索，我不确定她到底去了哪里······所以哪里都有可能。",
				["successMessageText"] = "谢谢。这些线索很重要。",
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest6.5 全境封锁");
	}

	private void CreateQuest7()
	{
		string text = "65a0000000000000000001ba";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(C[48], 0, "65a0000000000000000001bb", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { CounterCondition(C[51], 0, K[13], new List<QuestConditionCounterCondition> { UseItemSub(C[52], "65a0000000000000000001a2") }, 1.0) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward> { ItemReward(D[33], "65a0000000000000000001a2", 1.0) },
			["Success"] = new List<Reward>
			{
				AssortUnlockReward(AU[4], "65a0000000000000000001a6", "65a0000000000000000001a2"),
				ExpReward(D[32], 8000.0)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q7", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [C[51]] = "使用一次Aster的人造血。" }, new Dictionary<string, string>
			{
				["name"] = "人造血",
				["description"] = "（在街区的咖啡店里，Aster和你面对面坐着，推给了你一杯还冒着热气的咖啡）\n又受伤了？唔····真麻烦啊，要是你死了，我的项链就········欸？没···没有，我是在说，我的战友万一死了我会很困扰的······那个······这个，你先拿走吧，啊，记的要省着点用——唔······算了，还是保住你的性命最重要，你千万不能死哦。\n我不太确定能不能生效，你先拿去用一下试试好了，没有效果的话我再改改······\n嗯？······你觉的我在拿你当小白鼠？怎么会····我只是不确定药效厉不厉害而已······你不想用就别用了！还给我！",
				["note"] = "使用一次Aster的人造血",
				["startedMessageText"] = "（在街区的咖啡店里，Aster和你面对面坐着，推给了你一杯还冒着热气的咖啡）\n又受伤了？唔····真麻烦啊，要是你死了，我的项链就········欸？没···没有，我是在说，我的战友万一死了我会很困扰的······那个······这个，你先拿走吧，啊，记的要省着点用——唔······算了，还是保住你的性命最重要，你千万不能死哦。\n我不太确定能不能生效，你先拿去用一下试试好了，没有效果的话我再改改······\n嗯？······你觉的我在拿你当小白鼠？怎么会····我只是不确定药效厉不厉害而已······你不想用就别用了！还给我！",
				["successMessageText"] = "怎么样？厉害吧？·······我从哪里搞来的？哼······你少管那么多。",
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest7 人造血");
	}

	private void CreateQuest8()
	{
		string text = "65a0000000000000000001bb";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(C[53], 0, "65a0000000000000000001b6", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { FindItemCondition(C[54], 0, "65a0000000000000000001a7", 1.0, onlyFoundInRaid: true) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = LocCustoms;
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>
			{
				ItemReward(D[36], "65a0000000000000000001ab", 1.0)
			},
			["Success"] = new List<Reward>
			{
				AssortUnlockReward(AU[5], "65a0000000000000000001ac", "65a0000000000000000001ab"),
				ExpReward(D[34], 12000.0),
				StandingReward(D[35], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q8", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [C[54]] = "带着Aster进入海关宿舍楼寻找可能的线索" }, new Dictionary<string, string>
			{
				["name"] = "邪教",
				["description"] = "我目前有一条最可能，也是我调查了最久的线索，你知道邪教徒吗？我觉的是他们绑走了伊琳娜······\n······你问我她还活着的概率有多少？我是五天前和她分散的······只是五天而已，而且，伊琳娜是绝对不会死的，我和她有过约定，她一定会遵守的，你不需要担心这个。\n说回这条线索，要继续追查的话，果然还是要去邪教仪式的地点调查才可能有进展，·····但是，我······我根本找不到路，我听说海关的宿舍楼里有一个邪教仪式的举行地点······可是我之前经常跑到一个红红的厂房里·····\n嗯？······我是路痴？······什······什么啊······没有GPS，没有地图的话，想不迷路都难吧！\n哼······你要是这么自信的话，带我找找看。····钥匙？噗····原来你连开锁都不会啊。",
				["note"] = "带着Aster进入海关宿舍楼寻找可能的线索",
				["startedMessageText"] = "我目前有一条最可能，也是我调查了最久的线索，你知道邪教徒吗？我觉的是他们绑走了伊琳娜······\n······你问我她还活着的概率有多少？我是五天前和她分散的······只是五天而已，而且，伊琳娜是绝对不会死的，我和她有过约定，她一定会遵守的，你不需要担心这个。\n说回这条线索，要继续追查的话，果然还是要去邪教仪式的地点调查才可能有进展，·····但是，我······我根本找不到路，我听说海关的宿舍楼里有一个邪教仪式的举行地点······可是我之前经常跑到一个红红的厂房里·····\n嗯？······我是路痴？······什······什么啊······没有GPS，没有地图的话，想不迷路都难吧！\n哼······你要是这么自信的话，带我找找看。····钥匙？噗····原来你连开锁都不会啊。",
				["successMessageText"] = "··········哈哈····原来····原来在这里啊，欸······这是什么？",
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest8 邪教");
	}

	private void CreateQuest9()
	{
		string text = "65a0000000000000000001c0";
		string value = "嗯·····之前找到的那个东西······哈哈····完····完全不知道是什么呢·····本来还以为可能是伊琳娜戴着的东西，但是根本不是···\n你想知道我和伊琳娜是怎么分散的？唔······，其实也不算分散，只是伊琳娜和以前一样出门，说是······最近看到了一些行踪奇怪的人，然后就再也没有回来了。\n·······你问我为什么不跟她一起出去，我看起来很强？\n······这个······我···我其实也是有弱点的·····伊琳娜，伊琳娜比我厉害多了！\n...别再问了！快点给我出去！你还有事情要做的吧！那些商人是不是又给你派了一大堆任务？快走啦，有新线索的话我以后会再联系你的。";
		string value2 = "·········一个····两个·······哈····我也该出一趟门了。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(C[6], 0, "65a0000000000000000001bb", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { CounterCondition(C[62], 0, K[15], new List<QuestConditionCounterCondition> { ExitStatusSub(C[63], "Survived", "Runner") }, 1.0) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(D[43], 8000.0),
				StandingReward(D[44], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q9", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [C[62]] = "在任意战局撤离一次" }, new Dictionary<string, string>
			{
				["name"] = "对···对吗？",
				["description"] = value,
				["note"] = "在任意战局撤离一次",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest9 邪教？");
	}

	private void CreateQuest10()
	{
		string text = "65a0000000000000000001c5";
		string value = "（走在街区的路上时，你随手捡到了两把钥匙，去找找能开哪扇门吧。）";
		string value2 = "（你发财了，好好享受你的战利品吧。）";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(P[0], 0, "65a0000000000000000001c0", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { FindItemCondition(P[1], 0, "65a0000000000000000001a8", 1.0, onlyFoundInRaid: true) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "5714dc692459777137212e12";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>
			{
				ItemReward(D[49], "63a71e922b25f7513905ca20", 1.0),
				ItemReward(D[50], "63a71e86b7f4570d3a293169", 1.0)
			},
			["Success"] = new List<Reward>
			{
				ExpReward(D[45], 8000.0),
				ItemReward(D[47], "5c0a840b86f7742ffa4f2482", 1.0, unknown: true),
				ItemReward(D[48], "5b6d9ce188a4501afc1b2b25", 1.0, unknown: true),
				ItemReward(D[51], "65a0000000000000000001b0", 300.0, unknown: true),
				ItemReward("65a0000000000000000005f1", AsterBiometricKeycardTpl, 1.0, unknown: true),
				ItemReward("65a0000000000000000005f2", AsterCombatStimTpl, 1.0, unknown: true),
				ItemReward("65a0000000000000000005f3", AsterRejectionSerumTpl, 1.0, unknown: true),
				ItemReward("65a0000000000000000005fa", AsterToffeeTpl, 1.0, unknown: true),
				ItemReward("65a0000000000000000005fb", AsterToffeeTpl, 1.0, unknown: true)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q10", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [P[1]] = "在 Concordia 64 号公寓内找到 Aster 的鹦鹉雕像" }, new Dictionary<string, string>
			{
				["name"] = "飞来横财",
				["description"] = value,
				["note"] = "在 Concordia 64 号公寓内找到 Aster 的鹦鹉雕像",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest10 飞来横财");
	}

	private void CreateQuest11()
	{
		string text = "65a0000000000000000001c6";
		string value = "（晚上的时候，你藏身处的门被敲响了。）\n喂！！！大笨蛋你在里面吗？我·····我被抢劫了！！！\n··········等会·····这个箱子····这个玩偶······这不是我的东西吗！！·······你还给我！！";
		string value2 = "······我的箱子也还我！········什么叫我还欠你钱啊！！呜······你····你全拿走好了！！呜哇············\n（Aster哭着跑开了）";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(P[2], 0, "65a0000000000000000001c7", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { HandoverCondition(P[3], 0, new List<string> { "65a0000000000000000001a8" }, 1.0, onlyFoundInRaid: false) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(G[6], 4000.0),
				StandingReward(G[7], "65a0000000000000000000a2", -0.8)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q11", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [P[3]] = "上交Axel鹦鹉雕像。" }, new Dictionary<string, string>
			{
				["name"] = "飞来横祸",
				["description"] = value,
				["note"] = "上交Axel鹦鹉雕像。",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest11 飞来横祸");
	}

	private void CreateQuest105()
	{
		string text = "65a0000000000000000001c7";
		string value = "（Aster依旧没有联系你，先去做点别的事情吧。）";
		string value2 = "（你依旧没有看到任何可能和伊琳娜有关的线索，说到底，这种线索真的能够被注意到吗？在塔科夫里寻找一个失踪了五天的人，和大海捞针又有什么区别呢。）";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(P[4], 0, "65a0000000000000000001c5", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { CounterCondition(P[5], 0, K[2], new List<QuestConditionCounterCondition> { ExitStatusSub(P[6], "Survived", "Runner") }, 1.0) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward> { ExpReward(J[0], 8000.0) },
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q105", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [P[5]] = "在任意地点撤离一次" }, new Dictionary<string, string>
			{
				["name"] = "等待",
				["description"] = value,
				["note"] = "在任意地点撤离一次",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest10.5 等待");
	}

	private void CreateQuest115()
	{
		string text = "65a0000000000000000001c8";
		string value = "（你真的放心家被抄了的Aster一个人在外面吗？去找她吧。）";
		string value2 = "（你在64号的公寓里面找到了缩在沙发上的Aster，门外有几个已经被敲晕了的scav，很显然，你离开的时候并没有锁上房门，这些暴徒趁虚而入，彻底把Aster的家里弄的乱七八糟了，窗户已经被敲碎，连床板都被砸烂了。）";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(P[7], 0, "65a0000000000000000001c6", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { CounterCondition(P[8], 0, K[3], new List<QuestConditionCounterCondition>
			{
				ExitStatusSub(P[9], "Survived", "Runner"),
				LocationSub(P[10], "TarkovStreets")
			}, 1.0) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "5714dc692459777137212e12";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(J[1], 4000.0),
				StandingReward(J[2], "65a0000000000000000000a2", 0.3)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q115", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [P[8]] = "在街区撤离一次" }, new Dictionary<string, string>
			{
				["name"] = "寻找Aster",
				["description"] = value,
				["note"] = "在街区撤离一次",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest11.5 寻找Aster");
	}

	private void CreateQuest45()
	{
		string text = "65a0000000000000000001d0";
		string value = "···········";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition("65a0000000000000000001d2", 0, "65a0000000000000000001c8", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { GlobalVariableCondition("65a0000000000000000001d3", 0, "65a0000000000000000001d1", 1.0, "==") },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.Completion;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = true;
		quest.DialogueId = new MongoId(QA45[0]);
		quest.MailSettings = new QuestMailSettings
		{
			IsEnabled = true,
			FromTraderId = new MongoId("65a0000000000000000000a2"),
			EntryPoint = "InLobby",
			DialogueId = new MongoId(QA45[0]),
			DialogueTraderId = new MongoId("65a0000000000000000000a2"),
			WhileAvailableMessageText = text + " whileAvailableMessageText"
		};
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>(),
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q45", quest2);
		Dictionary<string, Dictionary<string, string>> dictionary = QuestLocales(text, new Dictionary<string, string>(), new Dictionary<string, string>
		{
			["name"] = "借住",
			["description"] = value,
			["note"] = " ",
			["startedMessageText"] = value,
			["successMessageText"] = value,
			["failMessageText"] = "",
			["acceptPlayerMessage"] = "",
			["declinePlayerMessage"] = "",
			["completePlayerMessage"] = "",
			["changeQuestMessageText"] = "任务已更新。"
		});
		foreach (string item in dictionary.Keys.ToList())
		{
			dictionary[item][text + " whileAvailableMessageText"] = value;
		}
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = dictionary
		});
		LogQuestResult(result, "Quest45 借住");
	}

	private void CreateChatQuest(string configKey, string questId, string doneVar, string startCondId, string finishCondId, string preQuestId, string[] pool, string label)
	{
		string value = "···········";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(questId);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(startCondId, 0, preQuestId, QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { GlobalVariableCondition(finishCondId, 0, doneVar, 1.0, "==") },
			Fail = new List<QuestCondition>()
		};
		quest.Description = questId + " description";
		quest.FailMessageText = "";
		quest.Name = questId + " name";
		quest.Note = questId + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.Completion;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = true;
		quest.DialogueId = new MongoId(pool[0]);
		quest.MailSettings = new QuestMailSettings
		{
			IsEnabled = true,
			FromTraderId = new MongoId("65a0000000000000000000a2"),
			EntryPoint = "InLobby",
			DialogueId = new MongoId(pool[0]),
			DialogueTraderId = new MongoId("65a0000000000000000000a2"),
			WhileAvailableMessageText = questId + " whileAvailableMessageText"
		};
		quest.StartedMessageText = questId + " startedMessageText";
		quest.SuccessMessageText = questId + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>(),
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields(configKey, quest2);
		Dictionary<string, Dictionary<string, string>> dictionary = QuestLocales(questId, new Dictionary<string, string>(), new Dictionary<string, string>
		{
			["name"] = "闲聊",
			["description"] = value,
			["note"] = " ",
			["startedMessageText"] = value,
			["successMessageText"] = value,
			["failMessageText"] = "",
			["acceptPlayerMessage"] = "",
			["declinePlayerMessage"] = "",
			["completePlayerMessage"] = "",
			["changeQuestMessageText"] = "任务已更新。"
		});
		foreach (string item in dictionary.Keys.ToList())
		{
			dictionary[item][questId + " whileAvailableMessageText"] = value;
		}
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = dictionary
		});
		LogQuestResult(result, label);
	}

	private void CreateQuest55()
	{
		CreateChatQuest("q55", "65a0000000000000000001d4", "65a0000000000000000001d5", "65a0000000000000000001d6", "65a0000000000000000001d7", "65a0000000000000000001b5", QA55, "Quest55 闲聊");
	}

	private void CreateQuest88()
	{
		CreateChatQuest("q88", "65a0000000000000000001d8", "65a0000000000000000001d9", "65a0000000000000000001da", "65a0000000000000000001db", "65a0000000000000000001b6", QA88, "Quest88 闲聊");
	}

	private void CreateQuest99()
	{
		CreateChatQuest("q99", "65a0000000000000000001dc", "65a0000000000000000001dd", "65a0000000000000000001de", "65a0000000000000000001df", "65a0000000000000000001bb", QA99, "Quest99 闲聊");
	}

	private void CreateQuest134()
	{
		CreateChatQuest("q134", "65a0000000000000000004ca", "65a0000000000000000004cc", "65a0000000000000000004ce", "65a0000000000000000004cf", "65a0000000000000000001ca", QA134, "Quest134 闲聊");
	}

	private void CreateQuest134Dialogue()
	{
		BuildConfiguredDialog("q134", QA134, "65a0000000000000000004ca", "65a0000000000000000004cc", "q134");
	}

	// v4.10.0：q14.22 闲聊——Leaf 解锁后出现的主界面闲聊对话（文档 Aster新增.txt 14.22：boreas 海报同款，
	// 主访问界面出现新的对话按钮，点击进入）。NotDisplayed + InLobby + InstantComplete；
	// AFS=Leaf 的 q211「沉默之人」Success（⟺ Leaf 商人解锁；Leaf 未装时模板不存在，AFS 永不满足 →
	// 本任务对无 Leaf 的档案天然不出现）。入口在主访问菜单（CreateVisitDialogue 主菜单按钮，状态 {1,2,3}）；
	// 对话走完 doneVar=1 → Success → 按钮失效（对话一次后就不再出现）。
	private void CreateQuest1422()
	{
		string value = "···········";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(Quest1422Id);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Q1422LeafGateCondId, 0, LeafQuest211Id, QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { GlobalVariableCondition(Q1422AFFCondId, 0, Quest1422DoneVar, 1.0, "==") },
			Fail = new List<QuestCondition>()
		};
		quest.Description = Quest1422Id + " description";
		quest.FailMessageText = "";
		quest.Name = Quest1422Id + " name";
		quest.Note = Quest1422Id + " note";
		quest.TraderId = new MongoId(TraderId);
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.Completion;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = true;
		quest.SecretQuest = false;
		quest.NotDisplayedQuest = true;
		quest.DialogueId = new MongoId(QA1422[0]);
		quest.MailSettings = new QuestMailSettings
		{
			// v4.10.2：闲聊按文档（Aster新增.txt）只走主界面「玩家第一句」按钮进入，不发任何消息提示——
			// IsEnabled=false + 三类文案全空，消息中心不再出现「闲聊」访问邀请（此前 Leaf 解锁即下发）。
			IsEnabled = false,
			FromTraderId = new MongoId(TraderId),
			EntryPoint = "InLobby",
			DialogueId = new MongoId(QA1422[0]),
			DialogueTraderId = new MongoId(TraderId),
			WhileAvailableMessageText = Quest1422Id + " whileAvailableMessageText"
		};
		quest.StartedMessageText = Quest1422Id + " startedMessageText";
		quest.SuccessMessageText = Quest1422Id + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>(),
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q1422", quest2);
		Dictionary<string, Dictionary<string, string>> dictionary = QuestLocales(Quest1422Id, new Dictionary<string, string>(), new Dictionary<string, string>
		{
			["name"] = "闲聊",
			["description"] = value,
			["note"] = " ",
			["startedMessageText"] = "",
			["successMessageText"] = "",
			["failMessageText"] = "",
			["acceptPlayerMessage"] = "",
			["declinePlayerMessage"] = "",
			["completePlayerMessage"] = "",
			["changeQuestMessageText"] = "任务已更新。"
		});
		foreach (string item in dictionary.Keys.ToList())
		{
			dictionary[item][Quest1422Id + " whileAvailableMessageText"] = "";
		}
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = dictionary
		});
		LogQuestResult(result, "Quest14.22 闲聊");
	}

	private void CreateQuest1422Dialogue()
	{
		BuildConfiguredDialog("q1422", QA1422, Quest1422Id, Quest1422DoneVar, "q1422");
	}

	private void CreateQuest12()
	{
		string text = "65a0000000000000000001c9";
		string value = "（Aster抬起头来看了看你，很快又低下了头）\n······你还来做什么····那些已经够还你三十万了吧·····\n·····都怪我······把钥匙弄丢了，出门找线索还迷路了·····一直到晚上才找到回家的路······伊琳娜的东西····我的东西全都······\n不····不是你的问题。不如说····还好被你捡到了。如果钥匙被别人捡走了·········\n·····不过，还好·····还好之前从身上拿给你的东西腾出来了空间，我最重要的东西全都被我塞在身上了·······\n·····\n（Aster突然猛猛摇了摇头）\n不对不对！就是你的问题！你····你要赔我！你要帮我把····把这里打扫干净！然后····那个坏掉的门也得封住！不能再让别人进来了······\n还····还有·····那个········你的家大吗？\n···哈？鬼才信啊！你这种随手就能掏出来三十万的人怎么可能住的是防空洞！那个地下室一看就很大！我·······我只睡地板也可以的·····";
		string value2 = "······这······这是·······你住的·····地方？\n······这里是天堂吗·······\n（Aster像个好奇的小孩子一样在你藏身处的砖砖瓦瓦里翻来翻去，看着那些你收拾好的设施和装满了各种东西的仓库，终于她好像玩累了，自顾自的靠在了墙边准备睡觉，不管你怎么邀请她睡在床上她都雷打不动，甚至一边摇头一边睡着了）";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(P[11], 0, "65a0000000000000000001c8", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { HideoutAreaCondition(P[12], 0, HideoutAreas.RestSpace, 1) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(J[3], 10000.0),
				StandingReward(J[4], "65a0000000000000000000a2", 0.3)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q12", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [P[12]] = "带Aster回家，为她准备好藏身处的休息处" }, new Dictionary<string, string>
			{
				["name"] = "家",
				["description"] = value,
				["note"] = "带Aster回家，为她准备好藏身处的休息处",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest12 家");
	}

	private void CreateQuest13()
	{
		string text = "65a0000000000000000001ca";
		string value = "唔·····早上好······\n哈·······今天你有事情要做吗？我还是想出去找伊琳娜······如果你今天有时间的话，我·····我可以和你一起出去吗？我自己一个人总是迷路····昨天连钥匙也丢了。\n····真的？太好了·······还有，我昨天好像看到一辆黑色的汽车带着别人开走了，我还没坐过能动的汽车呢······我是说，坐车回这里一定很快吧！再也不用跑那么久了······\n·····啊····要····要钱？\n·······";
		string value2 = "（你和Aster坐在汽车后座的座位上，她一直在看着窗外不断飞掠过的街景，显得有些异样的沉默）";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(P[13], 0, "65a0000000000000000001c9", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { CounterCondition(P[14], 0, K[4], new List<QuestConditionCounterCondition>
			{
				ExitStatusSub(P[15], "Survived", "Runner"),
				LocationSub(P[16], "TarkovStreets"),
				ExitNameSub(Q[11], "E7_car")
			}, 1.0) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "5714dc692459777137212e12";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(J[5], 12000.0),
				StandingReward(J[6], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q13", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [P[14]] = "和Aster一起在街区里通过黑车撤离点撤离一次" }, new Dictionary<string, string>
			{
				["name"] = "两个人",
				["description"] = value,
				["note"] = "和Aster一起在街区里通过黑车撤离点撤离一次",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest13 两个人");
	}

	private void CreateQuest131()
	{
		string text = "65a0000000000000000001cb";
		string value = "（回到藏身处，Aster一头把自己关进了小房间里不让你进来。直到晚上才打开了房门，手中拿着一根白色的针剂）\n谢谢你今天一起陪我出去······我···我有些事情想告诉你······\n就是····那个，以后出门的时候，你可不可以····能不开枪就不开枪？\n为什么？·····因为······呃···我心善····\n（Aster低着头沉默了一会，轻轻呼出了一口气）\n··········如果我们遇见伊琳娜的话·······我不想有·····误伤的可能性。我会把那群人都敲晕保护好你的。当然···要是觉的这个要求太过分，不答应也没关系的。\n总之······谢谢你，愿意陪我一起出来，陪我一起做这种任性的事情。\n那个·····这个你先拿去用吧。我改良了一下之前捡到的注射器，具体的效果····我也不太清楚，但是肯定不会有害的！";
		string value2 = "怎么样？哼哼·····我做的东西，当然不会有问题了。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(P[18], 0, "65a0000000000000000004ca", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { CounterCondition(P[19], 0, K[5], new List<QuestConditionCounterCondition> { UseItemSub(P[20], "65a0000000000000000001ad") }, 1.0) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>
			{
				ItemReward(J[7], "65a0000000000000000001ad", 1.0)
			},
			["Success"] = new List<Reward>
			{
				AssortUnlockReward(AU[6], "65a0000000000000000001ae", "65a0000000000000000001ad"),
				AssortUnlockReward(AU[10], RestoreStimAssortId, AsterRestoreStimTpl),
				ExpReward(J[8], 12000.0),
				StandingReward(J[9], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q131", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [P[19]] = "在战局内使用一次Aster的战斗针剂" }, new Dictionary<string, string>
			{
				["name"] = "战斗针剂",
				["description"] = value,
				["note"] = "在战局内使用一次Aster的战斗针剂",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest13.1 战斗针剂");
	}

	// q13.5 大扫除时间——q13.1 完成后解锁；完成条件=任意地点撤离一次（撤离即完成，死亡/MIA 不计入）；
	// 奖励仅为 12000 经验 + 0.1 Aster 好感；不再修改玩家藏身处。
	private void CreateQuest135()
	{
		string text = Quest135CleanId;
		string value = "那个·····虽然这里确实很有秘密行动中心的感觉·····但是总感觉有哪里不对········\n哼哼······Aster大人今天心情好，勉为其难帮你打扫一下好了······你先出去一趟。\n······我···我又不会乱搞，伊琳娜平时出去的时候都是我在打扫房间的······\n······\n你···你再不出去我把你家拆了！！！！！";
		string value2 = "······怎么样？应该不会看不出来变化吧·····";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Q135CleanAFSCondId, 0, Quest131Id, QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition>
			{
				CounterCondition(Q135CleanAFFCondId, 0, Q135CleanCounterId, new List<QuestConditionCounterCondition>
				{
					// 任意地点、任意安全撤离方式（存活/runner/转场/离开）一次即完成
					ExitStatusSub(Q135CleanExitSubId, "Survived", "Runner", "Left", "Transit")
				}, 1.0)
			},
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId(TraderId);
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.Completion;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(Q135CleanExpRewardId, 12000.0),
				StandingReward(Q135CleanStandRewardId, TraderId, 0.1)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q135", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [Q135CleanAFFCondId] = "在任意地点撤离一次" }, new Dictionary<string, string>
			{
				["name"] = "大扫除时间！",
				["description"] = value,
				["note"] = "在任意地点撤离一次",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest13.5 大扫除时间");
	}

	private void CreateQuest14()
	{
		string text = "65a000000000000000000117";
		string value = "今天也一起出门吧。嗯·····附近想找的地方我都找的差不多了·····今天去中心区怎么样？我听说那里也有接人的汽车······\n·····咳····我····我也没有很想坐汽车······可是汽车总比跑回来快吧！反······反正你那么有钱，坐一坐怎么了······";
		string value2 = "（你将这件胸挂当做普通的战利品带回了藏身处想要修修看，然而Aster在看到那件防弹衣上的弹孔之后突然安静了下来）\n······这是·····\n（Aster看着那件防弹衣迟迟没有出声，抬起头看向了你）\n那个·······你之前···遇见过多少用.50子弹的人？";
		string value3 = "在中心区寻找可能的线索。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(P[21], 0, "65a0000000000000000001cc", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { FindItemCondition(P[25], 0, "65a000000000000000000116", 1.0, onlyFoundInRaid: true) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "653e6760052c01c1c805532f";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(J[10], 12000.0),
				StandingReward(J[11], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q14", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [P[25]] = value3 }, new Dictionary<string, string>
			{
				["name"] = "线索",
				["description"] = value,
				["note"] = value3,
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest14 线索");
	}

	private static QuestConditionCounterCondition KillsSub(string id, string target, HashSet<string>? weapons, double minDistance, List<string>? savageRoles = null)
	{
		return new QuestConditionCounterCondition
		{
			Id = new MongoId(id),
			DynamicLocale = false,
			Target = new ListOrT<string>(null, target),
			Weapon = weapons,
			SavageRole = (savageRoles ?? new List<string>()),
			Distance = new CounterConditionDistance
			{
				Value = minDistance,
				CompareMethod = ">="
			},
			ConditionType = "Kills"
		};
	}

	private static QuestCondition LeaveItemCondition(string id, int index, string targetTpl, double value, double plantTime, List<string> zoneIds)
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
			Type = null,
			Target = new ListOrT<string>(new List<string> { targetTpl }, null),
			OnlyFoundInRaid = false,
			IncludeEquipment = false,
			DogtagLevel = 0,
			MinDurability = 0.0,
			MaxDurability = 100.0,
			IsEncoded = false,
			OneSessionOnly = false,
			IsResetOnConditionFailed = false,
			IsNecessary = true,
			DoNotResetIfCounterCompleted = false,
			PlantTime = plantTime,
			ZoneIds = zoneIds,
			ConditionType = "LeaveItemAtLocation",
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

	private void CreateQuest133()
	{
		string text = "65a0000000000000000001cc";
		string value = "我想去森林里看一看·····我和伊琳娜一起在那个地方留下了很多回忆，她去那里休息了也说不定····\n和我一起吗？";
		string value2 = "······还是没有啊·····";
		string value3 = "和Aster一起在森林撤离一次";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(R[79], 0, "65a0000000000000000001cb", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { CounterCondition(R[80], 0, R[81], new List<QuestConditionCounterCondition>
			{
				ExitStatusSub(R[82], "Survived", "Runner"),
				LocationSub(R[83], "Woods")
			}, 1.0) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = LocWoods;
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(R[84], 12000.0),
				StandingReward(R[85], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q133", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [R[80]] = value3 }, new Dictionary<string, string>
			{
				["name"] = "森林",
				["description"] = value,
				["note"] = value3,
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest13.3 森林");
	}

	private void CreateQuest75()
	{
		string text = "65a000000000000000000310";
		string value = "嗯····你需要武器吗？\n···我对这些东西不太了解，这些都是伊琳娜平时用的，她有好多好多把······你先试试？如果需要的话，和我说一声就可以了。";
		string value2 = "······你脸上是什么表情·····总····总之是需要对吧？我去给你拿·····";
		string value3 = "使用沙漠之鹰l5.50ae在战局里击杀任一一个目标。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(W[0], 0, "65a0000000000000000001b6", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { CounterCondition(W[1], 0, W[2], new List<QuestConditionCounterCondition> { KillsSub(W[3], "Any", new HashSet<string> { "669fa39b48fc9f8db6035a0c" }, 0.0) }, 1.0) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "any";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>
			{
				ItemReward(V[0], "669fa39b48fc9f8db6035a0c", 1.0, new List<ItemPart>
				{
					new ItemPart
					{
						Id = V[1],
						Template = "669fa47da0bab4e8510d9526",
						ParentId = V[0],
						SlotId = "mod_barrel"
					},
					new ItemPart
					{
						Id = V[2],
						Template = "66a0da76b6f47fcfeb025e96",
						ParentId = V[0],
						SlotId = "mod_pistolgrip"
					},
					new ItemPart
					{
						Id = V[3],
						Template = "669fa4d97a09bc295603b496",
						ParentId = V[0],
						SlotId = "mod_reciever"
					},
					new ItemPart
					{
						Id = V[4],
						Template = "65a0000000000000000001af",
						ParentId = V[0],
						SlotId = "mod_magazine"
					},
					new ItemPart
					{
						Id = V[5],
						Template = "65a0000000000000000001b0",
						ParentId = V[4],
						SlotId = "cartridges",
						Location = 0,
						Stack = 14.0
					},
					new ItemPart
					{
						Id = V[6],
						Template = "668fe5ec4315934ba10c6f96",
						ParentId = V[1],
						SlotId = "mod_sight_front"
					},
					new ItemPart
					{
						Id = V[7],
						Template = "668fe5e1800f0244f9036e46",
						ParentId = V[3],
						SlotId = "mod_sight_rear"
					},
					new ItemPart
					{
						Id = V[8],
						Template = "65a0000000000000000001b0",
						ParentId = V[0],
						SlotId = "patron_in_weapon",
						Location = 0,
						Stack = 1.0
					}
				}),
				ItemReward(V[10], "65a0000000000000000001af", 1.0),
				ItemReward(V[11], "65a0000000000000000001af", 1.0),
				ItemReward(V[12], "65a0000000000000000001b0", 50.0),
				ItemReward(V[13], "65a0000000000000000001b0", 50.0)
			},
			["Success"] = new List<Reward>
			{
				AssortUnlockReward(AU[7], "65a000000000000000000315", "669fa39b48fc9f8db6035a0c"),
				AssortUnlockReward(AU[8], "65a000000000000000000316", "65a0000000000000000001af"),
				AssortUnlockReward(AU[9], "65a000000000000000000317", "65a0000000000000000001b0"),
				ExpReward(W[4], 8000.0),
				StandingReward(W[5], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q75", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [W[1]] = value3 }, new Dictionary<string, string>
			{
				["name"] = "武器",
				["description"] = value,
				["note"] = value3,
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest7.5 武器");
	}

	private void CreateQuest145()
	{
		string text = "65a000000000000000000135";
		string value = "这·····这一定是伊琳娜打的！她平时就是带着之前我交给你的枪出门的！\n（Aster找到了一颗0.50口径的沙漠之鹰子弹和弹孔对比，脸上的表情越来越焦急了）\n你看！一模一样！你在哪里找到这件防弹衣的？带我回去！";
		string value2 = "（你没有再获得有用的信息，一颗子弹，除了几个弹孔之外，就再也没有其他有用的线索了。Aster一直在试着寻找伊琳娜那标志性的发丝，但同样也是一无所获，你们继续将搜索范围扩大到了整个中心区，但依旧没有任何可能指向伊琳娜的线索。\n经过了无数个小时的搜索，你们身心俱疲的回到了藏身处，刚刚燃起的希望在你们两个人漫长的沉默中再次黯淡）";
		string value3 = "在中心区的餐厅二楼寻找可能的线索。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Q[7], 0, "65a000000000000000000117", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { FindItemCondition(Q[8], 0, "65a000000000000000000131", 1.0, onlyFoundInRaid: true) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "653e6760052c01c1c805532f";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(Q[9], 12000.0),
				StandingReward(Q[10], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q145", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [Q[8]] = value3 }, new Dictionary<string, string>
			{
				["name"] = "大搜查",
				["description"] = value,
				["note"] = value3,
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest14.5 大搜查");
	}

	private void CreateQuest15Ritual()
	{
		string text = "65a000000000000000000136";
		string value = "之前你从邪教房找到的那条项链·····虽然和伊琳娜没什么关系，但是我注意到了一个那些邪教里流传着的仪式，据说，只要用对方的信物，这种仪式就可以帮助他们找到想要找到的人·······\n···干嘛用那种眼神看着我·····我又不是要变成邪教徒，只要能找到伊琳娜，什么方法我都要试试。\n街区里应该还有两个类似的仪式地点，帮我找找，我要继续留在这里研究那个仪式。";
		string value2 = "嗯······找到了两个啊。·····怎么了吗？你看起来脸色不太好·····";
		string value3 = "在街区里找到两个邪教仪式地点并带回有关邪教仪式的线索。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Q15StartCondId, 0, "65a000000000000000000438", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { FindItemCondition(Q[12], 0, new List<string> { AsterCultAmuletTpl, AsterCultAmulet2Tpl }, 2.0, onlyFoundInRaid: true) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "5714dc692459777137212e12";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(Q[13], 12000.0),
				StandingReward(Q[14], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q150", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [Q[12]] = value3 }, new Dictionary<string, string>
			{
				["name"] = "仪式",
				["description"] = value,
				["note"] = value3,
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest15 仪式");
	}

	private void CreateQuest16()
	{
		string text = "65a000000000000000000137";
		string value = "还不够·····我听说有个军事基地里也有这种邪教仪式的地点，再帮我找找吧。";
		string value2 = "呼······这样一来，仪式需要的道具就齐全了····";
		string value3 = "在储备站里找到两个邪教仪式地点并带回有关邪教仪式的线索。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Q[15], 0, "65a000000000000000000136", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { FindItemCondition(Q[16], 0, new List<string> { AsterReserveCultAmuletTpl, AsterReserveCultAmulet2Tpl }, 2.0, onlyFoundInRaid: true) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "5704e5fad2720bc05b8b4567";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(Q[17], 12000.0),
				StandingReward(Q[18], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q16", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [Q[16]] = value3 }, new Dictionary<string, string>
			{
				["name"] = "化三归一",
				["description"] = value,
				["note"] = value3,
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest16 化三归一");
	}

	private void CreateQuest17()
	{
		string text = "65a000000000000000000138";
		string value = "所有需要的东西都准备好了。但是······如果想要完成仪式，需要同时在五个仪式地点安放护身符。\n我已经按照指引把伊琳娜的东西绑定到护身符上了，我跑的快一点，应该可以在时限内放好四个·······剩下那一个需要你帮我。";
		string value2 = "（你回到藏身处，Aster早已在门口等待着你。）\n大概····成功了吧，谢谢你帮我。接下来，只要等待仪式成功就可以了······";
		string value3 = "携带仪式用护身符。";
		string value4 = "在街区的仪式地点放置护身符。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Q[19], 0, "65a000000000000000000137", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition>
			{
				FindItemCondition(Q[20], 0, "65a000000000000000000133", 1.0, onlyFoundInRaid: false),
				LeaveItemCondition(Q[21], 1, "65a000000000000000000133", 1.0, 10.0, new List<string> { "Zone_silient_hill_ward" })
			},
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "5714dc692459777137212e12";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward> { ItemReward(Q[22], "65a000000000000000000133", 1.0) },
			["Success"] = new List<Reward>
			{
				ExpReward(Q[23], 12000.0),
				StandingReward(Q[24], "65a0000000000000000000a2", 0.4)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q17", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string>
			{
				[Q[20]] = value3,
				[Q[21]] = value4
			}, new Dictionary<string, string>
			{
				["name"] = "世界之眼的指引",
				["description"] = value,
				["note"] = value4,
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest17 世界之眼的指引");
	}

	private void CreateQuest42()
	{
		string text = "65a000000000000000000437";
		string value = "··········我饿了。";
		string value2 = "······\n（Aster沉默的和你一起找到了城市里各种商店的食物存货，把那里吃的东西全部都炫光了）";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Dinner[0], 0, "65a000000000000000000135", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition>
			{
				CounterCondition(Dinner[1], 0, Dinner[2], new List<QuestConditionCounterCondition> { VisitPlaceSub(Dinner[3], ProduktZone1) }, 1.0),
				CounterCondition(Dinner[4], 1, Dinner[5], new List<QuestConditionCounterCondition> { VisitPlaceSub(Dinner[6], ProduktZone2) }, 1.0),
				CounterCondition(Dinner[7], 2, Dinner[8], new List<QuestConditionCounterCondition> { VisitPlaceSub(Dinner[9], ProduktZone3) }, 1.0),
				CounterCondition(Dinner[10], 3, Dinner[11], new List<QuestConditionCounterCondition> { VisitPlaceSub(Dinner[12], ProduktZone4) }, 1.0)
			},
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "5714dc692459777137212e12";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(Dinner[13], 12000.0),
				StandingReward(Dinner[14], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q42", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string>
			{
				[Dinner[1]] = "和Aster一起搜索Nikitskaya大街的Shestyorochka商店并吃掉那里的所有食物",
				[Dinner[4]] = "和Aster一起搜索Primorsky大道的Sparja商店并吃掉那里的所有食物",
				[Dinner[7]] = "和Aster一起搜索Pinewood酒店的Sparja商店并吃掉那里的所有食物",
				[Dinner[10]] = "和Aster一起搜索Concordia区的Goshan商店并吃掉那里的所有食物"
			}, new Dictionary<string, string>
			{
				["name"] = "晚餐",
				["description"] = value,
				["note"] = "和Aster一起吃光街区四家商店的所有食物。",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest42 晚餐");
	}

	private void CreateQuest43()
	{
		string text = "65a000000000000000000438";
		string value = "（Aster根本没有停下意思，一声不吭的拉着你往储备站走去。）";
		string value2 = "呼······\n···谢谢你愿意陪我来。";
		Quest quest = NewAsterQuest();
		quest.Id = new MongoId(text);
		quest.CanShowNotificationsInGame = true;
		quest.Conditions = new QuestConditionTypes
		{
			AvailableForStart = new List<QuestCondition> { QuestStatusCondition(Dinner[15], 0, "65a000000000000000000437", QuestStatusEnum.Success) },
			AvailableForFinish = new List<QuestCondition> { CounterCondition(Dinner[16], 0, Dinner[17], new List<QuestConditionCounterCondition> { VisitPlaceSub(Dinner[18], ReserveFoodZone) }, 1.0) },
			Fail = new List<QuestCondition>()
		};
		quest.Description = text + " description";
		quest.FailMessageText = "";
		quest.Name = text + " name";
		quest.Note = text + " note";
		quest.TraderId = new MongoId("65a0000000000000000000a2");
		quest.Location = "5704e5fad2720bc05b8b4567";
		quest.Image = "/files/quest/icon/default.jpg";
		quest.Type = QuestTypeEnum.PickUp;
		quest.IsStoryQuest = false;
		quest.IsKey = false;
		quest.Restartable = false;
		quest.InstantComplete = false;
		quest.SecretQuest = false;
		quest.StartedMessageText = text + " startedMessageText";
		quest.SuccessMessageText = text + " successMessageText";
		quest.AcceptPlayerMessage = "";
		quest.AcceptanceAndFinishingSource = "eft";
		quest.DeclinePlayerMessage = "";
		quest.CompletePlayerMessage = "";
		quest.ChangeQuestMessageText = "任务已更新。";
		quest.Rewards = new Dictionary<string, List<Reward>>
		{
			["Started"] = new List<Reward>(),
			["Success"] = new List<Reward>
			{
				ExpReward(Dinner[19], 12000.0),
				StandingReward(Dinner[20], "65a0000000000000000000a2", 0.2)
			},
			["Fail"] = new List<Reward>()
		};
		quest.Status = QuestStatusEnum.AvailableForStart;
		quest.Side = "Pmc";
		quest.ProgressSource = "eft";
		quest.RankingModes = new List<string>();
		quest.GameModes = new List<string>();
		quest.ArenaLocations = new List<string>();
		Quest quest2 = quest;
		ApplyQuestFields("q43", quest2);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest2,
			Locales = QuestLocales(text, new Dictionary<string, string> { [Dinner[16]] = "和Aster一起找到储备站地堡里的食物储存地并吃光那里的所有食物" }, new Dictionary<string, string>
			{
				["name"] = "因此，你毋须畏惧黑暗，大啖食粮之刻已至",
				["description"] = value,
				["note"] = "和Aster一起找到储备站地堡里的食物储存地并吃光那里的所有食物。",
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest43 大啖食粮");
	}

	private void CreateQuest0()
	{
		string text = "65a0000000000000000004c0";
		string value = "一份诅咒，一份祝福，你真的要接受它吗？";
		string value2 = "窥见终局者不必遵守规则，心安理得的收下吧。";
		string value3 = "上交8000000卢布、500欧元与1000美元。";
		Quest quest = new Quest
		{
			Id = new MongoId(text),
			CanShowNotificationsInGame = true,
			Conditions = new QuestConditionTypes
			{
				AvailableForStart = new List<QuestCondition> { LevelCondition("65a0000000000000000004c1", 0, 1) },
				AvailableForFinish = new List<QuestCondition>
				{
					HandoverCondition("65a0000000000000000004c2", 0, new List<string> { "5449016a4bdc2d6f028b456f" }, 8000000.0, onlyFoundInRaid: false),
					HandoverCondition("65a0000000000000000004c3", 1, new List<string> { "569668774bdc2da2298b4568" }, 500.0, onlyFoundInRaid: false),
					HandoverCondition("65a0000000000000000004c4", 2, new List<string> { "5696686a4bdc2da3298b456a" }, 1000.0, onlyFoundInRaid: false)
				},
				Fail = new List<QuestCondition>()
			},
			Description = text + " description",
			FailMessageText = "",
			Name = text + " name",
			Note = text + " note",
			TraderId = new MongoId("65a0000000000000000000a2"),
			Location = "any",
			Image = "/files/quest/icon/default.jpg",
			Type = QuestTypeEnum.PickUp,
			IsStoryQuest = false,
			IsKey = false,
			Restartable = false,
			InstantComplete = false,
			SecretQuest = false,
			StartedMessageText = text + " startedMessageText",
			SuccessMessageText = text + " successMessageText",
			AcceptPlayerMessage = "",
			AcceptanceAndFinishingSource = "eft",
			DeclinePlayerMessage = "",
			CompletePlayerMessage = "",
			ChangeQuestMessageText = "任务已更新。",
			Rewards = new Dictionary<string, List<Reward>>
			{
				["Started"] = new List<Reward>(),
				["Success"] = new List<Reward>
				{
					ItemReward("65a0000000000000000004c5", AsterToffeeTpl, 1.0, unknown: false),
					ItemReward("65a0000000000000000005f5", AsterToffeeTpl, 1.0, unknown: false),
					ItemReward("65a0000000000000000005f6", AsterToffeeTpl, 1.0, unknown: false),
					ItemReward("65a0000000000000000005f7", AsterToffeeTpl, 1.0, unknown: false),
					ItemReward("65a0000000000000000005f8", AsterToffeeTpl, 1.0, unknown: false)
				},
				["Fail"] = new List<Reward>()
			},
			Status = QuestStatusEnum.AvailableForStart,
			Side = "Pmc",
			ProgressSource = "eft",
			RankingModes = new List<string>(),
			GameModes = new List<string>(),
			ArenaLocations = new List<string>()
		};
		ApplyQuestFields("q0", quest);
		CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
		{
			NewQuest = quest,
			Locales = QuestLocales(text, new Dictionary<string, string>
			{
				["65a0000000000000000004c2"] = "上交8000000卢布。",
				["65a0000000000000000004c3"] = "上交500欧元。",
				["65a0000000000000000004c4"] = "上交1000美元。"
			}, new Dictionary<string, string>
			{
				["name"] = "自未来归塑万物",
				["description"] = value,
				["note"] = value3,
				["startedMessageText"] = value,
				["successMessageText"] = value2,
				["failMessageText"] = "",
				["acceptPlayerMessage"] = "",
				["declinePlayerMessage"] = "",
				["completePlayerMessage"] = "",
				["changeQuestMessageText"] = "任务已更新。"
			})
		});
		LogQuestResult(result, "Quest0 自未来归塑万物");
	}

    // ==================== v2.19：q18-q21 大海/恶魔/医疗救助/猎人的忠告 ====================

    // q18 大海（完成17）：游戏内显示假目标（去海边找豪华房子），实际在任意地区击杀任意1个目标（含PMC），Aster 昏迷
    private void CreateQuest18()
    {
        string q = Quest18Id;
        string qStartText = "（Aster有些后知后觉的捂住了脸，似乎现在才意识到自己把希望托付到邪教仪式上的行为有多不合理）\n呼·····我到底在干什么啊······伊琳娜说不定只是出了一趟远门而已·······她很厉害的······我想象不出来到底有谁能拦住她······\n······你·····你和她谁更厉害？这····这还用说吗！伊琳娜肯定是最厉害的！你要是和她遇见，肯定一个照面就会被拿下的！\n哈······我·····我想去海边看看······听说那里还有特别豪华的房子，我和伊琳娜以前经常换地方住，一开始是住在森林里的，后来那里驻扎了一大堆打都打不完的人······呼·····要是以后可以和伊琳娜一起住在海边就好了·········\n······要和我一起去吗？";
        string qSuccessText = "（你们并没有完成一开始的目标，在去往海边的路上发生了意外，Aster晕过去了。她看起来非常痛苦，即使在昏迷的过程中也痛苦的低吟着，仿佛在经历一场永不完结的噩梦。）";
        string goalText = "前往海岸线，在海边逛逛，找到那个豪华的房子。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(R[0], 0, Quest17Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    CounterCondition(R[1], 0, R[2], new List<QuestConditionCounterCondition>
                    {
                        KillsSub(R[3], "Any", null, 0.0)
                    }, 1.0)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = LocShoreline,
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = false,
            SecretQuest = false,
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "任务已更新。",
            Rewards = new Dictionary<string, List<Reward>>
            {
                ["Started"] = new List<Reward>(),
                ["Success"] = new List<Reward>
                {
                    ExpReward(R[5], 2000.0),
                    // v3.7.0：q18 好感奖励改为未知奖励（q20 同款 Unknown=true，完成后才揭晓）
                    StandingReward(R[6], TraderId, -0.6, true),
                    // 2026-12-31：q18 大海完成 → 自动解锁猎人 Jaeger（原版 TraderUnlock + TraderDialogueUnlock 奖励，
                    // 与猎人原版解锁任务同款机制；老档由 EnsureTraderUnlocked 幂等补解锁）
                    TraderUnlockReward(R[4], JaegerTraderId),
                    TraderDialogueUnlockReward(R[7], JaegerTraderId)
                },
                ["Fail"] = new List<Reward>()
            },
            Status = QuestStatusEnum.AvailableForStart,
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
        ApplyQuestFields("q18", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [R[1]] = goalText
            }, new Dictionary<string, string>
            {
                ["name"] = "大海",
                ["description"] = qStartText,
                ["note"] = goalText,
                ["startedMessageText"] = qStartText,
                ["successMessageText"] = qSuccessText,
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = "任务已更新。"
            })
        });
        LogQuestResult(result, "Quest18 大海");
    }

    // q19 恶魔（完成18）：枢纽任务。q20 / q21 任一分支 Success 时通过奖励写入 MedicalBranchDoneVar，
    // 本任务 AFF 条件满足后由客户端按 instantComplete 自动置为成功（原版 Tour 同款结构）。
    private void CreateQuest19()
    {
        string q = Quest19Id;
        string qStartText = "（在你们去往海边的路上，一向反应迅捷的Aster仿佛失去了对敌人的感知能力，一名拿着匕首的pmc在一个拐角蹲伏着想要杀死她，而面对突袭她甚至没有做出任何反应，在那柄匕首即将刺入Aster脖颈的时候，你连开了数枪精准的将那名pmc的全身上下都射成了筛子，尸体倒下压在了Aster的身上，涌出的鲜血将她的整个面容几乎都浸成了红色，Aster呆立在了原地，直到你靠近将那具尸体甩开，她才在你的触碰下倒进了你的怀里。\n你抱着已经昏迷的Aster回到了藏身处，用湿毛巾为她清理了身上的血迹，但她看起来依旧非常痛苦，浑身都在颤抖着。\n必须要帮助她才行，去找到能够改变现状的人吧。）";
        string qSuccessText = "你做出了正确的决定，Aster的呼吸平稳下来了，带着她回到藏身处吧。";
        string goalText = "找到能够帮助Aster的人，Therapist和Jaeger或许会对这种事情有经验。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(R[8], 0, Quest18Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    // q20 / q21 任一分支成功时，其 Success 奖励写入 MedicalBranchDoneVar；
                    // 本条件满足后由客户端按 instantComplete 自动完成。
                    GlobalVariableCondition(R[9], 0, MedicalBranchDoneVar, 1.0, ">=")
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "任务已更新。",
            Rewards = new Dictionary<string, List<Reward>>
            {
                ["Started"] = new List<Reward>(),
                ["Success"] = new List<Reward>
                {
                    ExpReward(R[11], 8000.0)
                },
                ["Fail"] = new List<Reward>()
            },
            Status = QuestStatusEnum.AvailableForStart,
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
        ApplyQuestFields("q19", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [R[9]] = goalText
            }, new Dictionary<string, string>
            {
                ["name"] = "恶魔",
                ["description"] = qStartText,
                ["note"] = goalText,
                ["startedMessageText"] = qStartText,
                ["successMessageText"] = qSuccessText,
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = "任务已更新。"
            })
        });
        LogQuestResult(result, "Quest19 恶魔");
    }

    // q21 猎人的忠告（Jaeger，q18 完成后可接）：森林锯木厂小屋找普萘洛尔（q8 模式 FiR，撤离回藏身处手动完成）。
    // 完成后通过 GlobalVariable 奖励标记分支完成；q24 解锁 q25。
    private void CreateQuest21()
    {
        string q = Quest21Id;
        string qStartText = "你好。\n······你抱着的人·······不······我大概能猜到发生过什么，见过太多了。\n谢谢你愿意来找我，但我不敢打包票能治好她，去找个专业的医生才是你应该做的，清楚症状并不代表我是医生。\n不过，既然你愿意将她送过来，我也愿意先试一试，至于你要带她去找个真正的医生，还是帮我在伐木场里找些药物，都由你决定。";
        string qSuccessText = "（你将药物带给了Jaeger，他正在给Aster注射针剂，在喂Aster吃下你带来的药物之后，她的呼吸终于平复下来了。）";
        string goalText = "在森林伐木场的小屋里找到普萘洛尔特效药。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(R[20], 0, Quest18Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    FindItemCondition(R[21], 0, AsterPropranololTpl, 1.0, true)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(JaegerTraderId),
            Location = LocWoods,
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = false,
            SecretQuest = false,
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "任务已更新。",
            Rewards = new Dictionary<string, List<Reward>>
            {
                ["Started"] = new List<Reward>(),
                ["Success"] = new List<Reward>
                {
                    ExpReward(R[23], 3000.0),
                    // v3.7.0：q21 新增未知奖励 +0.1 Aster 好感（q20 同款 Unknown=true；config 已有 standing 0.1 同步生效）
                    StandingReward(Q21UnknownStandingId, TraderId, 0.1, true),
                    // 分支完成标记：q19 AFF 读取该变量后自动成功
                    GlobalVariableReward(R[91], MedicalBranchDoneVar, 1.0)
                },
                ["Fail"] = new List<Reward>()
            },
            Status = QuestStatusEnum.AvailableForStart,
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
        ApplyQuestFields("q21", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [R[21]] = goalText
            }, new Dictionary<string, string>
            {
                ["name"] = "猎人的忠告",
                ["description"] = qStartText,
                ["note"] = goalText,
                ["startedMessageText"] = qStartText,
                ["successMessageText"] = qSuccessText,
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = "任务已更新。"
            })
        });
        LogQuestResult(result, "Quest21 猎人的忠告");
    }


    // q24 过去（Jaeger，完成 q21 好结局后可接）：无完成条件，接取即可一键完成（同 q1.5/q3 空 AFF）。
    // 完成后写 DrugQuestUnlockVar，解锁 q25「药物」。
    private void CreateQuest24()
    {
        string q = Quest24Id;
        string qStartText = "这样就暂时安全了。\n···别着急谢我，就像我说的，只是暂时安全了。之后如何，还是要靠她自己，我无意去刺探你们的情报，每个人都有不愿意想起的过去，但像她这么严重的应激障碍，我确实没有见过多少，那份创伤与她经历的事情息息相关，你必须注意。\n带她回去吧，我能做的已经到头了，这些药物你拿走，一天三次喂给她，如果不够······去外面找找看吧。不要再让她遇见上次一样的情况，如果再次发作，恐怕只会更加严重。";
        string qSuccessText = "（向Jaeger道谢之后，你带着Aster回到了藏身处。）";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    // q21 好结局分支专属（q20 医疗救助分支已移除）
                    QuestStatusCondition(R[72], 0, Quest21Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>(),
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(JaegerTraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = false,
            SecretQuest = false,
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "任务已更新。",
            Rewards = new Dictionary<string, List<Reward>>
            {
                ["Started"] = new List<Reward>(),
                ["Success"] = new List<Reward>
                {
                    ExpReward(R[73], 3000.0),
                    // q21 分支走完 q24 后解锁 q25「药物」
                    GlobalVariableReward(R[93], DrugQuestUnlockVar, 1.0)
                },
                ["Fail"] = new List<Reward>()
            },
            Status = QuestStatusEnum.AvailableForStart,
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
        ApplyQuestFields("q24", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
            }, new Dictionary<string, string>
            {
                ["name"] = "过去",
                ["description"] = qStartText,
                ["note"] = " ",
                ["startedMessageText"] = qStartText,
                ["successMessageText"] = qSuccessText,
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = "任务已更新。"
            })
        });
        LogQuestResult(result, "Quest24 过去");
    }

    // q25 药物（Aster，完成 q24 后可接）：在街区三个药店分别拾取普萘洛尔/强效镇静剂/曲唑酮（FiR，回藏身处手动完成）。
    private void CreateQuest25Med()
    {
        string q = Quest25MedId;
        string qStartText = "（你照顾了Aster一天，按时喂给她食物、水分和药物，她的面容终于宁静下来了，身体也不再紧绷，仿佛真的睡着了一样。\nJaeger给你的药物并不算多，你需要自己去找到一些，现在正是个好机会，出门找到药物，然后快点回来吧。）";
        string qSuccessText = "（找到药品回来，在你走进藏身处的门时，Aster好像有了一些要苏醒的踪迹。去和她聊聊吧。）";
        string goalText = "搜索街区里的所有药店，找到Aster需要的药物。";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    // v4.9.13：正常主线 q24 完成后解锁；医疗救助（q20）分支完成后直接解锁
                    GlobalVariableCondition(R[74], 0, DrugQuestUnlockVar, 1.0, ">=")
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    FindItemCondition(R[75], 0, AsterStreetPropranololTpl, 1.0, true),
                    FindItemCondition(R[76], 0, AsterSedativeTpl, 1.0, true),
                    FindItemCondition(R[77], 0, AsterTrazodoneTpl, 1.0, true)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = LocStreets,
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = false,
            SecretQuest = false,
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "任务已更新。",
            Rewards = new Dictionary<string, List<Reward>>
            {
                ["Started"] = new List<Reward>(),
                ["Success"] = new List<Reward>
                {
                    ExpReward(R[78], 8000.0)
                },
                ["Fail"] = new List<Reward>()
            },
            Status = QuestStatusEnum.AvailableForStart,
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
        ApplyQuestFields("q25m", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [R[75]] = "在街区的药店里找到普萘洛尔特效药。",
                [R[76]] = "在街区的药店里找到强效镇静剂。",
                [R[77]] = "在街区的药店里找到曲唑酮特效药。"
            }, new Dictionary<string, string>
            {
                ["name"] = "药物",
                ["description"] = qStartText,
                ["note"] = goalText,
                ["startedMessageText"] = qStartText,
                ["successMessageText"] = qSuccessText,
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = "任务已更新。"
            })
        });
        LogQuestResult(result, "Quest25 药物");
    }

    // q26 苏醒（隐藏线性对话任务，完成 q25 后由 InLobby 藏身处邮件入口进入 3D 对话，不进任务面板）：
    // 对话走到 NPC complete 节点时 AcceptQuest 接取并置 Quest26DoneVar=1，instantComplete 自动 Success，解锁 q27。
    // 已删除坏结局分支，q26 为线性好结局，结构与 q45/q134 一致。
    private void CreateQuest26()
    {
        string q = Quest26Id;
        string ellipsis = "···········";
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(T[0], 0, Quest25MedId, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    GlobalVariableCondition(T[1], 0, Quest26DoneVar, 1.0, "==")
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = QuestTypeEnum.Completion,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            NotDisplayedQuest = true,
            DialogueId = new MongoId(S[0]),
            MailSettings = new QuestMailSettings
            {
                IsEnabled = true,
                FromTraderId = new MongoId(TraderId),
                EntryPoint = "InLobby",
                DialogueId = new MongoId(S[0]),
                DialogueTraderId = new MongoId(TraderId),
                WhileAvailableMessageText = q + " whileAvailableMessageText"
            },
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "任务已更新。",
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
        ApplyQuestFields("q26", quest);
        Dictionary<string, Dictionary<string, string>> locales = QuestLocales(q, new Dictionary<string, string>(), new Dictionary<string, string>
        {
            ["name"] = "苏醒",
            ["description"] = ellipsis,
            ["note"] = " ",
            ["startedMessageText"] = ellipsis,
            ["successMessageText"] = ellipsis,
            ["failMessageText"] = "",
            ["acceptPlayerMessage"] = "",
            ["declinePlayerMessage"] = "",
            ["completePlayerMessage"] = "",
            ["changeQuestMessageText"] = "任务已更新。"
        });
        // 藏身处邮件可用期间正文（mailSettings 入口消息），统一省略号
        foreach (string lang in locales.Keys.ToList())
        {
            locales[lang][q + " whileAvailableMessageText"] = EllipsisFor(lang);
        }
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = locales
        });
        LogQuestResult(result, "Quest26 苏醒");
    }

    // q27 甜品（正常面板，q26 好结局 Success 后解锁）：五种甜食任意凑够 5 份（FiR），回藏身处提交扣物。
    private void CreateQuest27()
    {
        string q = Quest27Id;
        string qStartText = "（Aster像报菜名一样报出了各种你听都没听过的甜点，虽然你不能满足她，但找到一些新鲜的甜食对你来说应该不在话下，满足她任性的要求吧）";
        string qSuccessText = "···唔姆唔姆········射射······\n（你拿着甜食一口一口的喂她，或许现在是和她聊天的好时机？）";
        string goalText = "上交五份在战局中找到的甜食。";
        List<string> sweets = SweetTpls.ToList();
        Quest quest = new Quest
        {
            Id = new MongoId(q),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>
                {
                    QuestStatusCondition(T[5], 0, Quest26Id, QuestStatusEnum.Success)
                },
                AvailableForFinish = new List<QuestCondition>
                {
                    FindItemCondition(T[6], 0, sweets, 5.0, true),
                    HandoverCondition(T[7], 0, sweets, 5.0, true)
                },
                Fail = new List<QuestCondition>()
            },
            Description = q + " description",
            FailMessageText = "",
            Name = q + " name",
            Note = q + " note",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = (QuestTypeEnum)0,
            IsStoryQuest = false,
            IsKey = false,
            Restartable = false,
            InstantComplete = false,
            SecretQuest = false,
            StartedMessageText = q + " startedMessageText",
            SuccessMessageText = q + " successMessageText",
            AcceptPlayerMessage = "",
            AcceptanceAndFinishingSource = "eft",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            ChangeQuestMessageText = "任务已更新。",
            Rewards = new Dictionary<string, List<Reward>>
            {
                ["Started"] = new List<Reward>(),
                ["Success"] = new List<Reward>
                {
                    ExpReward(T[8], 3000.0),
                    StandingReward(T[9], TraderId, 0.6, false)
                },
                ["Fail"] = new List<Reward>()
            },
            Status = QuestStatusEnum.AvailableForStart,
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
        ApplyQuestFields("q27", quest);
        CreateQuestResult result = _customQuestService.CreateQuest(new NewQuestDetails
        {
            NewQuest = quest,
            Locales = QuestLocales(q, new Dictionary<string, string>
            {
                [T[6]] = "在战局中找到五份甜食。",
                [T[7]] = "上交五份在战局中找到的甜食。"
            }, new Dictionary<string, string>
            {
                ["name"] = "甜品",
                ["description"] = qStartText,
                ["note"] = goalText,
                ["startedMessageText"] = qStartText,
                ["successMessageText"] = qSuccessText,
                ["failMessageText"] = "",
                ["acceptPlayerMessage"] = "",
                ["declinePlayerMessage"] = "",
                ["completePlayerMessage"] = "",
                ["changeQuestMessageText"] = "任务已更新。"
            })
        });
        LogQuestResult(result, "Quest27 甜品");
    }

    // ==================== v2.40：A1——q39 完成后门票链任务在客户端实时「可以接取」====================
    // 给原版 ForHumanity 结局任务与「门票」章节容器的模板注入 AFS 条件 Quest(q39 Success)：
    // 客户端原生条件连接器在 q39 完成的瞬间实时评估，任务以「可以接取」状态出现在面板中；
    // 玩家接取后即为 Started，读卡器门禁随之放行。不修改原版任务的 id/奖励/判定。
    private void InjectTicketGateStartConditions()
    {
        try
        {
            foreach (var pair in new[] { (VanillaForHumanityQuestId, Z[37]), (VanillaEndingTicketChapterId, Z[38]) })
            {
                if (_templateTable.Quests.TryGetValue(new MongoId(pair.Item1), out Quest tpl))
                {
                    tpl.Conditions ??= new QuestConditionTypes
                    {
                        AvailableForStart = new System.Collections.Generic.List<QuestCondition>(),
                        AvailableForFinish = new System.Collections.Generic.List<QuestCondition>(),
                        Fail = new System.Collections.Generic.List<QuestCondition>()
                    };
                    tpl.Conditions.AvailableForStart ??= new System.Collections.Generic.List<QuestCondition>();
                    bool hasQuestCond = false;
                    foreach (var c in tpl.Conditions.AvailableForStart)
                    {
                        if (c.ConditionType == "Quest") { hasQuestCond = true; break; }
                    }
                    if (!hasQuestCond)
                    {
                        tpl.Conditions.AvailableForStart.Add(QuestStatusCondition(pair.Item2, 0, Quest39Id, QuestStatusEnum.Success));
                        Detail("[Aster] 门票链任务已注入接取条件(q39 Success): " + pair.Item1);
                    }
                }
                else
                {
                    _logger.Warning("[Aster] 门票链任务模板未找到: " + pair.Item1);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] InjectTicketGateStartConditions 失败: " + ex);
        }
    }

    // ==================== v2.39：继承者结局动态呈现（借用原版「为了全人类」结局）====================
    // q39 完成的存档：结算时为了全人类结局的 标题/文字/徽章插图 呈现为 Aster 版；未完成则完全原版。
    // 判定时机：客户端结算时请求 /client/ending/localization 与 /client/ending/list，均携带 sessionID，按请求动态分支。

    // q39 是否已完成（Success）
    private static bool IsAsterHeirProfile(MongoId sessionID)
    {
        try
        {
            PmcData? pmc = TraderAccess.ProfileHelper?.GetPmcProfile(sessionID);
            if (pmc?.Quests == null) return false;
            foreach (QuestStatus q in pmc.Quests)
            {
                if ((string)q.QId == Quest39Id)
                {
                    return q.Status >= QuestStatusEnum.Success;
                }
            }
        }
        catch (Exception ex)
        {
            TraderAccess.Logger?.Warning("[Aster] IsAsterHeirProfile 失败: " + ex.Message);
        }
        return false;
    }

    // /client/ending/localization：q39 完成 → 覆写「为了全人类」结局的 标题/说明 键（全语言）
    public class EndingLocalizationPatch : AbstractPatch
    {
        public EndingLocalizationPatch() : base("aster.ending.localization")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return typeof(EndingCallbacks).GetMethod("GetLocalization");
        }

        [PatchPostfix]
        private static void Postfix(EndingRequest info, MongoId sessionID, ref ValueTask<string> __result)
        {
            try
            {
                if ((string)info.EndingId != VanillaForHumanityEndingId || !IsAsterHeirProfile(sessionID))
                {
                    return;
                }

                var node = System.Text.Json.Nodes.JsonNode.Parse(__result.Result);
                var loc = node?["localization"] ?? node?["Localization"];
                if (loc == null)
                {
                    return;
                }

                string defaultName = "第一及最后一位继承者";
                string defaultCaption = "逃离这里吧，为了我们所有人。";
                string defaultDescription = "在整个世界都陷入火海之前，你背负着一切逃离了这里，为了她，为了伊琳娜，为了所有人。你带出了伊琳娜的计划、她的名单、她无数年的心血，对泰拉集团、对无名者的阴影战争一触即发，要过多久我们才能真的将这个组织完全瓦解？无人能够知晓。\n一切才刚刚开始，时间会证明你所背负的一切究竟是否值得，或许未来有一天，你会和Aster一起在一个铺满鲜花的城市里相遇，像她所说的那般，普普通通的活着。";
                string sys = VanillaForHumanitySystemName;

                int replaced = 0;
                foreach (var langPair in loc.AsObject())
                {
                    var dict = langPair.Value?.AsObject();
                    if (dict == null) continue;
                    // 12.27 本地化接口：按语言读 endings 段（key = 结局 id 或 SystemName），缺省回落中文原文
                    EndingLocaleOverride? endingLocale = GetEndingLocaleOverride(langPair.Key, VanillaForHumanityEndingId, sys);
                    string name = LocaleTextOr(endingLocale?.Name, defaultName);
                    string caption = LocaleTextOr(endingLocale?.Caption, defaultCaption);
                    string description = LocaleTextOr(endingLocale?.Description, defaultDescription);
                    var overrides = new Dictionary<string, string>
                    {
                        [sys + " name"] = name,
                        [sys + "_name"] = name,
                        [sys + " caption"] = caption,
                        [sys + "_caption"] = caption,
                        [sys + " description"] = description,
                        [sys + "_description"] = description
                    };
                    foreach (var kv in overrides)
                    {
                        if (dict[kv.Key] != null)
                        {
                            dict[kv.Key] = kv.Value;
                            replaced++;
                        }
                    }
                }

                __result = new ValueTask<string>(node.ToJsonString());
                TraderAccess.Logger?.Info("[Aster] 继承者结局文本已动态替换（q39 完成，覆写 " + replaced + " 个键）");
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Warning("[Aster] EndingLocalizationPatch 失败: " + ex);
            }
        }
    }

    // /client/ending/list：q39 完成 → 替换「为了全人类」结局奖励卡的徽章插图（image/bigImage）
    public class EndingListBadgePatch : AbstractPatch
    {
        public EndingListBadgePatch() : base("aster.ending.badge")
        {
        }

        protected override MethodBase? GetTargetMethod()
        {
            return typeof(DataCallbacks).GetMethod("GetEndingList");
        }

        [PatchPostfix]
        private static void Postfix(MongoId sessionID, ref ValueTask<string> __result)
        {
            try
            {
                if (!IsAsterHeirProfile(sessionID))
                {
                    return;
                }

                var node = System.Text.Json.Nodes.JsonNode.Parse(__result.Result);
                var elements = node?["elements"] ?? node?["Elements"];
                if (elements == null)
                {
                    return;
                }

                int swapped = 0;
                foreach (var element in elements.AsArray())
                {
                    if (element == null) continue;
                    var sys = (string?)element["systemName"];
                    var eid = (string?)element["id"];
                    if (sys != VanillaForHumanitySystemName && eid != VanillaForHumanityEndingId) continue;

                    var rewards = element["rewards"]?.AsArray();
                    if (rewards == null) continue;
                    foreach (var reward in rewards)
                    {
                        var illus = reward?["illustrationConfig"];
                        if (illus == null) continue;
                        if (illus["image"] != null) { illus["image"] = AsterHeirBadgeImagePath; swapped++; }
                        if (illus["bigImage"] != null) { illus["bigImage"] = AsterHeirBadgeImagePath; swapped++; }
                    }
                }

                if (swapped > 0)
                {
                    __result = new ValueTask<string>(node.ToJsonString());
                    TraderAccess.Logger?.Info("[Aster] 继承者结局徽章已替换（q39 完成，" + swapped + " 处插图 → Aster.png）");
                }
            }
            catch (Exception ex)
            {
                TraderAccess.Logger?.Warning("[Aster] EndingListBadgePatch 失败: " + ex);
            }
        }
    }

    // ==================== v2.42：数据驱动对话解析器 ====================
    // 从 config 的 steps 数组构建完整的对话状态机。每一步：
    //   {"a": "text"}                          → NpcLine（Aster台词）
    //   {"p": "text"}                          → PlayerLine（玩家台词/回应）
    //   {"p": "text", "goto": "label"}         → PlayerLine（选项，跳到对应标签）
    //   {"p": "离开", "quit": true}            → Quit按钮
    //   {"a": "text", "complete": true}        → 双NpcLineQ（自动接取+置完成标记）
    //   {"a": "text", "label": "name"}         → NpcLine（goto目标，label不额外显示）
    // ==================== v2.37 节点图编译器：照图施工 + 硬校验 ====================
    // 一个节点 = 一个对话状态号（BFS 分配）；a/p 行自动推进到 next；options 组的多条玩家行共享同一状态号；
    // complete/completeQuest 生成“目标未接取→接取+置完成变量 / 已接取→仅置完成变量”双行；
    // quit 节点/选项生成离开按钮（退出后重进对话从头开始）。任何悬空跳转、不可达节点、缺失离开路径都会抛错。

    private void BuildDialogFromGraph(DialogGraphConfig graph, string[] pool, string questId, string doneVarId, string label, string source, string dialogKey)
    {
        var nodes = graph.Nodes ?? throw new Exception(label + " 对话图缺少 nodes");
        string start = graph.Start ?? throw new Exception(label + " 对话图缺少 start");

        // ---- 硬校验 ----
        var errors = new List<string>();
        foreach (KeyValuePair<string, DialogNodeConfig> kv in nodes)
        {
            string id = kv.Key;
            if (kv.Value is not DialogNodeConfig n)
            {
                errors.Add("节点 \"" + id + "\" 为空");
                continue;
            }
            int kinds = (n.A != null ? 1 : 0) + ((n.P != null && !n.Quit) ? 1 : 0) + (n.Options != null ? 1 : 0) + (n.Quit ? 1 : 0);
            if (kinds != 1)
            {
                errors.Add("节点 \"" + id + "\" 必须恰好具有 a/p/options/quit 之一");
            }
            if (n.Set != null)
            {
                foreach (string s in n.Set)
                {
                    if (!TryParseDialogSet(s, out _, out _))
                    {
                        errors.Add("节点 \"" + id + "\" 的 set 项非法 \"" + s + "\"（应为 变量名=整数）");
                    }
                }
            }
            if (n.CompleteQuest != null && ResolveDialogQuestId(n.CompleteQuest) == null)
            {
                errors.Add("节点 \"" + id + "\" 的 completeQuest 指向未知任务 \"" + n.CompleteQuest + "\"");
            }
            if (n.Options != null)
            {
                foreach (DialogOptionConfig o in n.Options)
                {
                    if (o is not DialogOptionConfig opt)
                    {
                        errors.Add("节点 \"" + id + "\" 存在空选项");
                        continue;
                    }
                    if (opt.P == null && !opt.Quit)
                    {
                        errors.Add("节点 \"" + id + "\" 的选项缺少 p");
                    }
                    if (!opt.Quit && (opt.Next == null || !nodes.ContainsKey(opt.Next)))
                    {
                        errors.Add("节点 \"" + id + "\" 的选项跳转到不存在的节点 \"" + opt.Next + "\"");
                    }
                    if (opt.Accept != null && ResolveDialogQuestId(opt.Accept) == null)
                    {
                        errors.Add("节点 \"" + id + "\" 的 accept 指向未知任务 \"" + opt.Accept + "\"");
                    }
                    if (opt.Qs != null && !TryParseDialogQs(opt.Qs, out _, out _))
                    {
                        errors.Add("节点 \"" + id + "\" 的 qs 格式非法 \"" + opt.Qs + "\"（应为 任务key=状态名[|状态名2]）");
                    }
                    if (opt.NeedVar != null && !(opt.NeedVar.Length == 24 && opt.NeedVar.StartsWith("65a0")))
                    {
                        errors.Add("节点 \"" + id + "\" 的 needVar 非法 \"" + opt.NeedVar + "\"（应为 24 位变量 id）");
                    }
                    if (opt.Set != null)
                    {
                        foreach (string s2 in opt.Set)
                        {
                            if (!TryParseDialogSet(s2, out _, out _))
                            {
                                errors.Add("节点 \"" + id + "\" 选项 set 项非法 \"" + s2 + "\"（应为 变量名=整数）");
                            }
                        }
                    }
                }
            }
            else if (!n.Quit)
            {
                if (n.Next == null || !nodes.ContainsKey(n.Next))
                {
                    errors.Add("节点 \"" + id + "\" 的 next 指向不存在的节点 \"" + n.Next + "\"");
                }
            }
        }
        if (!nodes.ContainsKey(start))
        {
            errors.Add("start 节点 \"" + start + "\" 不存在");
        }

        // 可达性检查（不可达=警告）；确认从 start 至少能走到一个离开节点
        if (errors.Count == 0)
        {
            var reach = new HashSet<string>();
            var stack = new Stack<string>();
            stack.Push(start);
            while (stack.Count > 0)
            {
                string id = stack.Pop();
                if (!reach.Add(id) || nodes[id] is not DialogNodeConfig rn)
                {
                    continue;
                }
                if (rn.Options != null)
                {
                    foreach (DialogOptionConfig o in rn.Options)
                    {
                        if (o?.Next != null)
                        {
                            stack.Push(o.Next);
                        }
                    }
                }
                else if (!rn.Quit && rn.Next != null)
                {
                    stack.Push(rn.Next);
                }
            }
            foreach (string id in nodes.Keys)
            {
                if (!reach.Contains(id))
                {
                    _logger.Warning("[Aster] " + label + " 对话节点 \"" + id + "\" 从 start 不可达（JSON 中孤立节点）");
                }
            }
            if (!reach.Any(id => nodes[id] is DialogNodeConfig rn2 && rn2.Quit))
            {
                errors.Add("从 start 出发没有任何路径能到达离开(quit)节点");
            }
        }
        if (errors.Count > 0)
        {
            throw new Exception(label + " 对话图校验失败 [" + source + "]: " + string.Join("; ", errors));
        }

        // ---- 状态分配：BFS，一个节点一个状态号 ----
        var stateOf = new Dictionary<string, int>();
        var bfs = new Queue<string>();
        stateOf[start] = 0;
        bfs.Enqueue(start);
        while (bfs.Count > 0)
        {
            DialogNodeConfig n = nodes[bfs.Dequeue()]!;
            var targets = new List<string>();
            if (n.Options != null)
            {
                foreach (DialogOptionConfig o in n.Options)
                {
                    if (o?.Next != null)
                    {
                        targets.Add(o.Next);
                    }
                }
            }
            else if (!n.Quit && n.Next != null)
            {
                targets.Add(n.Next);
            }
            foreach (string t in targets)
            {
                if (!stateOf.ContainsKey(t))
                {
                    stateOf[t] = stateOf.Count;
                    bfs.Enqueue(t);
                }
            }
        }

        // ---- 发射对话行 ----
        var lines = new List<TraderDialogLine>();
        var loc = new Dictionary<MongoId, string>();
        var origins = new Dictionary<MongoId, string>(); // v4.2.0：台词来源（nodes.<节点>.A/P / options.<节点>.<i>），供语言覆盖
        int si = 2; // pool[0]=元素Id/主变量 pool[1]=splitter
        string Nid()
        {
            if (si >= pool.Length)
            {
                throw new Exception(label + " 对话 id 池溢出（需要 > " + pool.Length + " 个）");
            }
            return pool[si++];
        }
        static double LineDur(string t)
        {
            double d = t.Length * 0.40 + 1.5;
            if (d < 2.0) d = 2.0;
            if (d > 45.0) d = 45.0;
            return d;
        }
        TraderDialogAnimationData AnimFor(string sid, string text)
        {
            TraderDialogAnimationData ad = DialogAnim(sid);
            ad.Subtitles[0].End = LineDur(text);
            return ad;
        }
        TraderDialogTrigger Trigger(int state, string? gatedQuestId = null, params StringOrInt[] statuses)
        {
            var conds = new List<TraderDialogCondition>
            {
                new TraderDialogVariableValueCondition
                {
                    Type = "VariableValue", VariableId = new MongoId(pool[0]),
                    Value = state, Operator = "=="
                }
            };
            if (gatedQuestId != null)
            {
                conds.Add(new TraderDialogQuestStatusCondition
                {
                    Type = "QuestStatus", QuestId = new MongoId(gatedQuestId), Status = statuses.ToList()
                });
            }
            return new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup { Type = "LogicalSubGroup", Conditions = conds }
                }
            };
        }
        TraderDialogTrigger QsTrigger(int state, string? qs)
        {
            if (qs == null)
            {
                return Trigger(state);
            }
            TryParseDialogQs(qs, out string? qKey, out List<int>? statuses);
            return Trigger(state, ResolveDialogQuestId(qKey!)!, statuses!.Select(v => new StringOrInt(v)).ToArray());
        }
        TraderDialogTrigger OptTrigger(int state, string? qs, DialogOptionConfig opt)
        {
            TraderDialogTrigger t = QsTrigger(state, qs);
            if (!string.IsNullOrEmpty(opt.NeedVar))
            {
                t.Conditions[0].Conditions.Add(new TraderDialogVariableValueCondition
                {
                    Type = "VariableValue",
                    VariableId = new MongoId(opt.NeedVar),
                    Value = (int)(opt.NeedVarValue ?? 1.0),
                    Operator = opt.NeedVarOp ?? "=="
                });
            }
            return t;
        }
        TraderDialogAction SetVar(string varId, int val, string scope) => new TraderDialogAction
        {
            Id = new MongoId(Nid()), Type = "SetVariable",
            VariableId = new MongoId(varId), Value = new StringOrInt(val), SaveScope = scope
        };
        TraderDialogAction AcceptQ(string qid) => new TraderDialogAction
        {
            Id = new MongoId(Nid()), Type = "AcceptQuest", QuestId = new MongoId(qid), NeedNotification = true
        };
        TraderDialogAction Quit() => new TraderDialogAction
        {
            Id = new MongoId(Nid()), Type = "QuitAction", NeedNotification = false
        };
        void NpcLine(string text, TraderDialogTrigger trigger, string? origin, params TraderDialogAction[] acts)
        {
            string lid = Nid(), sid = Nid();
            lines.Add(new TraderDialogLine
            {
                Id = new MongoId(lid), DialogSide = "Npc", IconType = "DialogBubble",
                ConfirmationKey = null, AnimationData = AnimFor(sid, text),
                Actions = acts.ToList(), Trigger = trigger, TraderId = new MongoId(TraderId)
            });
            loc[new MongoId(sid)] = text;
            if (origin != null) origins[new MongoId(sid)] = origin;
        }
        void PlayerLine(string text, int state, string icon, TraderDialogTrigger trigger, string? origin, params TraderDialogAction[] acts)
        {
            string lid = Nid(), sid = Nid();
            lines.Add(new TraderDialogLine
            {
                Id = new MongoId(lid), DialogSide = "Player", IconType = icon,
                ConfirmationKey = null, AnimationData = DialogAnim(sid),
                Actions = acts.ToList(), Trigger = trigger, TraderId = null
            });
            loc[new MongoId(sid)] = text;
            if (origin != null) origins[new MongoId(sid)] = origin;
        }
        List<TraderDialogAction>? ParseSets(List<string>? sets)
        {
            if (sets == null || sets.Count == 0)
            {
                return null;
            }
            var acts = new List<TraderDialogAction>();
            foreach (string s in sets)
            {
                TryParseDialogSet(s, out string name, out int val);
                string? vid = ResolveDialogVar(name);
                if (vid == null && name.Length == 24 && name.StartsWith("65a0")) vid = name;
                if (vid != null) acts.Add(SetVar(vid, val, "Profile"));
            }
            return acts;
        }

        var stateLog = new List<string>();
        foreach (var pair in stateOf.OrderBy(p => p.Value).ToList())
        {
            string id = pair.Key;
            int state = pair.Value;
            DialogNodeConfig n = nodes[id]!;

            if (n.Quit)
            {
                PlayerLine(n.P ?? "离开", state, "QuitIcon", Trigger(state), "nodes." + id + ".P", Quit());
                stateLog.Add(state + ":quit");
                continue;
            }

            if (n.Options != null)
            {
                for (int oi = 0; oi < n.Options.Count; oi++)
                {
                    DialogOptionConfig? o = n.Options[oi];
                    if (o is not DialogOptionConfig opt)
                    {
                        continue;
                    }
                    string optOrigin = "options." + id + "." + oi;
                    if (opt.Quit)
                    {
                        PlayerLine(opt.P ?? "离开", state, "QuitIcon", QsTrigger(state, opt.Qs), optOrigin, Quit());
                        continue;
                    }
                    var acts = new List<TraderDialogAction> { SetVar(pool[0], stateOf[opt.Next!], "Dialogue") };
                    List<TraderDialogAction>? optSets = ParseSets(opt.Set);
                    if (optSets != null) acts.AddRange(optSets);
                    if (opt.Accept != null)
                    {
                        // 双变体：目标任务未接取 → 选项带 AcceptQuest；已接取/已完成 → 选项仅推进
                        string accQuest = ResolveDialogQuestId(opt.Accept)!;
                        var accActs = new List<TraderDialogAction>(acts) { AcceptQ(accQuest) };
                        PlayerLine(opt.P!, state, "DialogBubble",
                            Trigger(state, accQuest, new StringOrInt(0), new StringOrInt(1)), optOrigin, accActs.ToArray());
                        PlayerLine(opt.P!, state, "DialogBubble",
                            Trigger(state, accQuest, new StringOrInt(2), new StringOrInt(3)), optOrigin, acts.ToArray());
                    }
                    else
                    {
                        PlayerLine(opt.P!, state, "DialogBubble", OptTrigger(state, opt.Qs, opt), optOrigin, acts.ToArray());
                    }
                }
                stateLog.Add(state + ":options(" + n.Options.Count + ")");
                continue;
            }

            string text = n.A ?? n.P ?? "";
            List<TraderDialogAction>? setActs = ParseSets(n.Set);
            if (n.Complete || n.CompleteQuest != null)
            {
                // 双行（NPC/玩家自动适配）：主目标未接取(Locked/AvailableForStart) → 接取+置完成变量；已接取/已完成 → 仅置完成变量。
                // 若同时 complete 与 completeQuest，则同一节点一并完成本任务与指定任务（q26 坏线节点 38：q26 + q26bad）。
                string primaryQuest = n.Complete ? questId : ResolveDialogQuestId(n.CompleteQuest!)!;
                string primaryDone = n.Complete ? doneVarId : ResolveDialogDoneVar(n.CompleteQuest!) ?? doneVarId;
                string? otherQuest = n.Complete && n.CompleteQuest != null ? ResolveDialogQuestId(n.CompleteQuest)! : null;
                string? otherDone = n.Complete && n.CompleteQuest != null ? ResolveDialogDoneVar(n.CompleteQuest) ?? doneVarId : null;

                void EmitCompleteLine(TraderDialogTrigger trigger, bool acceptPrimary)
                {
                    var acts = new List<TraderDialogAction>();
                    if (setActs != null) acts.AddRange(setActs);
                    if (acceptPrimary) acts.Add(AcceptQ(primaryQuest));
                    acts.Add(SetVar(primaryDone, 1, "Profile"));
                    if (otherQuest != null)
                    {
                        acts.Add(AcceptQ(otherQuest));
                        acts.Add(SetVar(otherDone!, 1, "Profile"));
                    }
                    acts.Add(SetVar(pool[0], stateOf[n.Next!], "Dialogue"));
                    string origin = n.A != null ? "nodes." + id + ".A" : "nodes." + id + ".P";
                    if (n.A != null)
                    {
                        NpcLine(text, trigger, origin, acts.ToArray());
                    }
                    else
                    {
                        PlayerLine(text, state, "DialogBubble", trigger, origin, acts.ToArray());
                    }
                }

                EmitCompleteLine(Trigger(state, primaryQuest, new StringOrInt(0), new StringOrInt(1)), true);
                EmitCompleteLine(Trigger(state, primaryQuest, new StringOrInt(2), new StringOrInt(3)), false);
                string tag = (n.Complete ? "self" : "") + (n.Complete && n.CompleteQuest != null ? "+" : "") + (n.CompleteQuest != null ? n.CompleteQuest : "");
                stateLog.Add(state + ":complete(" + tag + ")");
                continue;
            }

            var plainActs = new List<TraderDialogAction>();
            if (setActs != null) plainActs.AddRange(setActs);
            plainActs.Add(SetVar(pool[0], stateOf[n.Next!], "Dialogue"));
            TraderDialogTrigger trig = QsTrigger(state, n.Qs);
            if (n.A != null)
            {
                NpcLine(text, trig, "nodes." + id + ".A", plainActs.ToArray());
            }
            else
            {
                PlayerLine(text, state, "DialogBubble", trig, "nodes." + id + ".P", plainActs.ToArray());
            }
            stateLog.Add(state + (n.A != null ? ":a" : ":p"));
        }

        TraderDialogElement element = new TraderDialogElement
        {
            Id = new MongoId(pool[0]),
            IsStart = false,
            MainVariable = new MongoId(pool[0]),
            MainTrader = new MongoId(TraderId),
            SubTraders = new List<MongoId>(),
            StartPoints = new Dictionary<MongoId, int>
            {
                [new MongoId(pool[1])] = 0
            },
            Lines = lines,
            LocalizationDictionary = new Dictionary<string, Dictionary<MongoId, string>>()
        };
        foreach (string lang in DialogueLangs)
        {
            element.LocalizationDictionary[lang] = OverlayDialogLoc(dialogKey, loc, origins, lang);
        }
        RegisterDialogPlaceholders(element);
        _templateTable.Dialogue.Elements.Add(element);
        DialogueRegistered("[Aster] " + label + " dialogue registered [" + source + "] (nodes=" + nodes.Count + ", lines=" + lines.Count + ", ids=" + si + "/" + pool.Length + ") states: " + string.Join(" ", stateLog));
    }

    // 12.24：登记含 {占位符} 的对话文本（元素 + 语言 + 文本 id + 原始模板），供 ApplyDialogPlaceholders 按存档重写
    private static void RegisterDialogPlaceholders(TraderDialogElement element)
    {
        if (element.LocalizationDictionary == null) return;
        var seen = new HashSet<string>();
        foreach (var kv in element.LocalizationDictionary)
        {
            if (kv.Value == null) continue;
            foreach (var l in kv.Value)
            {
                if (string.IsNullOrEmpty(l.Value) || l.Value.IndexOf('{') < 0) continue;
                string key = kv.Key + "|" + (string)l.Key;
                if (!seen.Add(key)) continue;
                TraderAccess.DialogPlaceholderTemplates.Add((element, kv.Key, (string)l.Key, l.Value));
            }
        }
    }

    // 对话脚本中的任务 key → 任务 id（qs / accept / completeQuest 用）
    private static string? ResolveDialogQuestId(string key) => key switch
    {
        "q1" => Quest1Id, "q3" => Quest3Id, "q4" => Quest4Id, "q5" => Quest5Id,
        "q6" => Quest6Id, "q65" => Quest65Id, "q7" => Quest7Id, "q75" => Quest75Id, "q8" => Quest8Id,
        "q9" => Quest9Id, "q10" => Quest10Id, "q105" => Quest105Id, "q11" => Quest11Id, "q115" => Quest115Id,
        "q12" => Quest12Id, "q13" => Quest13Id, "q131" => Quest131Id, "q133" => Quest133Id, "q14" => Quest14Id,
        "q145" => Quest145Id, "q150" => Quest15RitualId,
        "q16" => Quest16Id, "q17" => Quest17Id, "q18" => Quest18Id, "q19" => Quest19Id,
        "q0" => Quest0Id, "q134" => Quest134Id, "q21" => Quest21Id, "q24" => Quest24Id, "q25" => Quest25Id,
        "q25m" => Quest25MedId, "q26" => Quest26Id, "q27" => Quest27Id,
        "q28" => Quest28Id, "q29" => Quest29Id, "q30" => Quest30Id, "q31" => Quest31Id, "q33" => Quest33Id,
        "q34" => Quest34Id, "q35" => Quest35Id, "q36" => Quest36Id, "q37" => Quest37Id, "q38" => Quest38Id,
        "q39" => Quest39Id, "q40" => Quest40Id,
        "q250" => Quest250Id, "q251" => Quest251Id, "q252" => Quest252Id, "q253" => Quest253Id,
        "q263" => Quest263Id, "q262" => Quest262Id, "q260" => Quest260Id,
        "q42" => Quest42Id, "q43" => Quest43Id, "q45" => Quest45Id,
        "q55" => Quest55Id, "q88" => Quest88Id, "q99" => Quest99Id,
        "story1" => QuestStory1Id, "story2" => QuestStory2Id, "story3" => QuestStory3Id, "story4" => QuestStory4Id,
        "story5" => QuestStory5Id, "story6" => QuestStory6Id, "story7" => QuestStory7Id, "story8" => QuestStory8Id,
        "story9" => QuestStory9Id, "story10" => QuestStory10Id, "story11" => QuestStory11Id, "story12" => QuestStory12Id,
        "story13" => QuestStory13Id, "story14" => QuestStory14Id, "story15" => QuestStory15Id, "story16" => QuestStory16Id,
        _ => null
    };

    // 对话脚本中的任务 key → 完成变量 id（completeQuest 置 1 即完成该任务）
    private static string? ResolveDialogDoneVar(string key) => key switch
    {
        "q26" => Quest26DoneVar,
        "q28" => Quest28DoneVar,
        "q33" => Quest33DoneVar,
        "q36" => Quest36DoneVar,
        "q38" => Quest38DoneVar,
        "q40" => Quest40DoneVarId,
        "q250" => Quest250DoneVar, "q251" => Quest251DoneVar, "q252" => Quest252DoneVar, "q253" => Quest253DoneVar,
        "q263" => Quest263DoneVar, "q262" => Quest262DoneVar, "q260" => Quest260DoneVar,
        "q45" => Quest45DoneVar,
        "q55" => Quest55DoneVar,
        "q88" => Quest88DoneVar,
        "q99" => Quest99DoneVar,
        _ => null
    };

    // 对话脚本中的变量名 → Profile 变量 id（set 用）
    private static string? ResolveDialogVar(string name) => name switch
    {
        "q26done" => Quest26DoneVar,
        "q28done" => Quest28DoneVar,
        "q33done" => Quest33DoneVar,
        "q36done" => Quest36DoneVar,
        "q38done" => Quest38DoneVar,
        "q40done" => Quest40DoneVarId,
        "q250done" => Quest250DoneVar, "q251done" => Quest251DoneVar, "q252done" => Quest252DoneVar, "q253done" => Quest253DoneVar,
        "q263done" => Quest263DoneVar, "q262done" => Quest262DoneVar, "q260done" => Quest260DoneVar,
        "q45done" => Quest45DoneVar,
        "q55done" => Quest55DoneVar,
        "q88done" => Quest88DoneVar,
        "q99done" => Quest99DoneVar,
        _ => null
    };

    private static bool TryParseDialogSet(string s, out string name, out int val)
    {
        name = "";
        val = 0;
        int eq = s.IndexOf('=');
        if (eq <= 0)
        {
            return false;
        }
        name = s.Substring(0, eq).Trim();
        return int.TryParse(s.Substring(eq + 1).Trim(), out val) && (ResolveDialogVar(name) != null || (name.Length == 24 && name.StartsWith("65a0")));
    }

    private static bool TryParseDialogQs(string qs, out string questKey, out List<int>? statuses)
    {
        questKey = "";
        statuses = null;
        int eq = qs.IndexOf('=');
        if (eq <= 0)
        {
            return false;
        }
        questKey = qs.Substring(0, eq).Trim();
        statuses = new List<int>();
        foreach (string part in qs.Substring(eq + 1).Split('|'))
        {
            int? v = ParseQuestStatusName(part);
            if (v == null)
            {
                return false;
            }
            statuses.Add(v.Value);
        }
        return statuses.Count > 0;
    }

    private static int? ParseQuestStatusName(string s)
    {
        switch (s.Trim())
        {
            case "Locked": return 0;
            case "AvailableForStart": return 1;
            case "Started": return 2;
            case "Success": return 3;
            case "Fail": return 4;
            case "FailRetryable": return 5;
            case "MarkedAsFailed": return 6;
            default: return int.TryParse(s.Trim(), out int v) ? v : (int?)null;
        }
    }

    // ==================== JSON 配置覆盖 ====================

    private void LoadQuestConfig(string modFolder)
    {
        LoadModConfig(modFolder); // v4.10.5：先读可选 config.json（verboseLoadLog），明细日志按开关输出
        _questConfig = new QuestConfigFile();
        // v2.35：商人基础文本默认值（回保失败消息按权威文档还原，去掉旧版尾部多余句）
        _traderTexts = new TraderTextsConfig
        {
            Location = "unknown",
            Description = "一个穿着女仆装的安静少女，在塔科夫经营着一间小店。她似乎知道很多不为人知的事。",
            InsuranceStart = "···又弄丢了？欸······我刚好要出一趟门，在哪？···只是顺路而已，别指望我能把所有东西都带回来。",
            InsuranceFound = "给你，下次小心一点。",
            InsuranceFailed = "不见了·········啊，是你啊，装···装备？哈哈·····我······我还没去呢··········",
            VisitChatPlayer = "哟。",
            VisitChatAster = "哼哼···哼哼哼······呜哇！你干嘛突然凑过来！····我····我在做东西呢······你不准看！",
            VisitShopPlayer = "还有存货吗？",
            VisitShopAster = "你······，哼······拿了快点走。",
            VisitQuestPlayer = "有新线索吗？",
            VisitQuestNew = "嗯·····你过来看看这个。",
            VisitQuestNone = "问来问去的（小声）········我还想问你呢！",
            VisitInviteMessage = AsterVisitInviteText
        };
        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        // v2.37：配置拆分为三份文件，各自独立加载、独立容错（改坏其中一份不影响其他部分）：
        //   tasks_config.json   普通任务(quests) + 商人基础文本(traderTexts)
        //   items_config.json   自定义物品文本(items)
        //   dialogs_config.json 对话任务脚本(dialogs，节点图格式)
        try
        {
            string p = IoPath.Combine(modFolder, "data", "tasks_config.json");
            if (File.Exists(p))
            {
                QuestConfigFile? f = JsonSerializer.Deserialize<QuestConfigFile>(File.ReadAllText(p), jsonOpts);
                if (f?.Quests != null) _questConfig.Quests = f.Quests;
                MergeTraderTexts(f?.TraderTexts);
                Detail("[Aster] Loaded tasks_config.json (" + _questConfig.Quests.Count + " quest entries)");
            }
            else
            {
                _logger.Warning("[Aster] tasks_config.json not found");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] Failed to load tasks_config.json: " + ex.Message);
        }

        try
        {
            string p = IoPath.Combine(modFolder, "data", "items_trader.json");
            if (File.Exists(p))
            {
                ItemConfigFile? f = JsonSerializer.Deserialize<ItemConfigFile>(File.ReadAllText(p), jsonOpts);
                if (f?.Items != null) _questConfig.Items = f.Items;
                TraderAccess.ShopLimitsRaw = f?.ShopLimits;
                if (f?.LoyaltyMultipliers?.Levels is { Count: > 0 } levels)
                {
                    var parsed = levels.Where(l => l is not null && l.Mult > 0).OrderBy(l => l.MinStanding).Select(l => (l.MinStanding, l.Mult)).ToList();
                    if (parsed.Count > 0)
                    {
                        TraderAccess.LoyaltyLevels = parsed;
                        Detail("[Aster] 好感限购倍率: " + string.Join(" / ", parsed.Select(l => l.MinStanding.ToString("0.#") + "→x" + l.Mult.ToString("0.#"))));
                    }
                }
                _shopResupply = f?.ShopResupply;
                Detail("[Aster] Loaded items_trader.json (" + (_questConfig.Items?.Count ?? 0) + " items, " + (TraderAccess.ShopLimitsRaw?.Count ?? 0) + " shop limits)");
            }
            else
            {
                _logger.Warning("[Aster] items_trader.json not found");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] Failed to load items_trader.json: " + ex.Message);
        }

        // v3.2：额外读取 items_quest.json，与 items_trader.json 合并（trader 中已存在的键不覆盖）
        try
        {
            string p = IoPath.Combine(modFolder, "data", "items_quest.json");
            if (File.Exists(p))
            {
                ItemConfigFile? f = JsonSerializer.Deserialize<ItemConfigFile>(File.ReadAllText(p), jsonOpts);
                if (f?.Items != null)
                {
                    _questConfig.Items ??= new Dictionary<string, ItemLocalesConfig>();
                    int merged = 0;
                    int flagged = 0;
                    foreach (var kv in f.Items)
                    {
                        if (!_questConfig.Items.ContainsKey(kv.Key))
                        {
                            _questConfig.Items[kv.Key] = kv.Value;
                            merged++;
                        }
                        // v2.59：清单内物品登记为死亡保留对象，并统一补 QuestItem=true
                        // （QuestItem 物品战局内拾取即自动进入任务物品栏，任务物品栏不随死亡掉落）
                        AsterQuestItemKeepPatch.QuestItemTpls.Add(new MongoId(kv.Key));
                        if (kv.Key != AsterRitualAmuletTpl && _templateTable.Items.TryGetValue(new MongoId(kv.Key), out TemplateItem? qi) && qi.Properties != null && !qi.Properties.QuestItem)
                        {
                            qi.Properties.QuestItem = true;
                            flagged++;
                        }
                    }
                    Detail("[Aster] Loaded items_quest.json (" + f.Items.Count + " items, merged " + merged + " new, total " + _questConfig.Items.Count + ", death-keep " + AsterQuestItemKeepPatch.QuestItemTpls.Count + ", quest-flag +" + flagged + ")");
                }
            }
            else
            {
                _logger.Warning("[Aster] items_quest.json not found");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] Failed to load items_quest.json: " + ex.Message);
        }

        try
        {
            string p = IoPath.Combine(modFolder, "data", "dialogs_config.json");
            if (File.Exists(p))
            {
                DialogConfigFile? f = JsonSerializer.Deserialize<DialogConfigFile>(File.ReadAllText(p), jsonOpts);
                if (f?.Dialogs != null) _questConfig.Dialogs = f.Dialogs;
                Detail("[Aster] Loaded dialogs_config.json (" + (_questConfig.Dialogs?.Count ?? 0) + " dialogs)");
            }
            else
            {
                _logger.Warning("[Aster] dialogs_config.json not found");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] Failed to load dialogs_config.json: " + ex.Message);
        }
    }

    // 配置里的 traderTexts 非空字段覆盖默认值
    private void MergeTraderTexts(TraderTextsConfig? cfg)
    {
        if (cfg == null)
        {
            return;
        }
        if (!string.IsNullOrEmpty(cfg.Location)) _traderTexts.Location = cfg.Location;
        if (!string.IsNullOrEmpty(cfg.Description)) _traderTexts.Description = cfg.Description;
        if (!string.IsNullOrEmpty(cfg.InsuranceStart)) _traderTexts.InsuranceStart = cfg.InsuranceStart;
        if (!string.IsNullOrEmpty(cfg.InsuranceFound)) _traderTexts.InsuranceFound = cfg.InsuranceFound;
        if (!string.IsNullOrEmpty(cfg.InsuranceFailed)) _traderTexts.InsuranceFailed = cfg.InsuranceFailed;
        if (!string.IsNullOrEmpty(cfg.VisitChatPlayer)) _traderTexts.VisitChatPlayer = cfg.VisitChatPlayer;
        if (!string.IsNullOrEmpty(cfg.VisitChatAster)) _traderTexts.VisitChatAster = cfg.VisitChatAster;
        if (!string.IsNullOrEmpty(cfg.VisitShopPlayer)) _traderTexts.VisitShopPlayer = cfg.VisitShopPlayer;
        if (!string.IsNullOrEmpty(cfg.VisitShopAster)) _traderTexts.VisitShopAster = cfg.VisitShopAster;
        if (!string.IsNullOrEmpty(cfg.VisitQuestPlayer)) _traderTexts.VisitQuestPlayer = cfg.VisitQuestPlayer;
        if (!string.IsNullOrEmpty(cfg.VisitQuestNew)) _traderTexts.VisitQuestNew = cfg.VisitQuestNew;
        if (!string.IsNullOrEmpty(cfg.VisitQuestNone)) _traderTexts.VisitQuestNone = cfg.VisitQuestNone;
        if (!string.IsNullOrEmpty(cfg.VisitInviteMessage))
        {
            _traderTexts.VisitInviteMessage = cfg.VisitInviteMessage;
            TraderAccess.VisitInviteMessage = cfg.VisitInviteMessage;
        }
    }

    // ==================== 自定义物品名称/描述（tasks_config.json -> items 覆盖）====================

    private Dictionary<string, LocaleDetails> BuildItemLocales(string tpl, Dictionary<string, LocaleDetails> defaults)
    {
        // ch = 唯一主档（DLL 内嵌默认 + json 覆盖）
        if (_questConfig?.Items != null && _questConfig.Items.TryGetValue(tpl, out ItemLocalesConfig? cfg))
        {
            MergeItemLocale(defaults, "ch", cfg.Ch);
        }
        // v4.2.4：DLL 不再内置任何非中文文本——en/ru 先以中文主档作回落底，
        // 再由 data/locales/<lang>.json 的 items 段覆盖（locales 文件夹是唯一翻译来源）
        foreach (string fallbackLang in new[] { "en", "ru" })
        {
            if (defaults.TryGetValue("ch", out LocaleDetails? chDetails) && chDetails != null)
            {
                defaults[fallbackLang] = new LocaleDetails
                {
                    Name = chDetails.Name,
                    ShortName = chDetails.ShortName,
                    Description = chDetails.Description
                };
            }
        }
        // v4.2.0：data/locales/<lang>.json 的 items 段覆盖（可新增语言）
        foreach (KeyValuePair<string, AsterLocaleFile> kv in _localeFiles)
        {
            if (kv.Value.Items != null && kv.Value.Items.TryGetValue(tpl, out ItemLocaleOverride? ov))
            {
                MergeItemLocale(defaults, kv.Key, new ItemLocaleLang
                {
                    Name = ov.Name,
                    ShortName = ov.ShortName,
                    Description = ov.Description
                });
            }
        }
        return defaults;
    }

    private static void MergeItemLocale(Dictionary<string, LocaleDetails> locales, string lang, ItemLocaleLang? cfg)
    {
        if (cfg == null)
        {
            return;
        }
        if (!locales.TryGetValue(lang, out LocaleDetails? details))
        {
            details = new LocaleDetails();
            locales[lang] = details;
        }
        if (!string.IsNullOrEmpty(cfg.Name)) details.Name = cfg.Name;
        if (!string.IsNullOrEmpty(cfg.ShortName)) details.ShortName = cfg.ShortName;
        if (!string.IsNullOrEmpty(cfg.Description)) details.Description = cfg.Description;
    }

    // 扫描 data/questimages/ 文件夹，把每张图注册为 /files/quest/icon/aster/<文件名>（去扩展名的路由 key）。
    private void RegisterQuestImages(string modFolder)
    {
        string dir = IoPath.Combine(modFolder, "data", "questimages");
        if (!Directory.Exists(dir))
        {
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
            _imageRouter.AddRoute("/files/quest/icon/aster/" + name, file);
            count++;
        }
        Detail("[Aster] Registered " + count + " custom quest image(s) from data/questimages");
    }

    // 解析任务图片：config 显式 image 优先；否则按约定 questimages/<key>.jpg|png 放图即用；返回 null 用默认图。
    private string? ResolveQuestImage(string key, QuestConfig qc)
    {
        string? img = qc.Image;
        if (string.IsNullOrWhiteSpace(img) && _modFolder != null)
        {
            string dir = IoPath.Combine(_modFolder, "data", "questimages");
            foreach (string ext in new[] { ".jpg", ".png", ".jpeg" })
            {
                string candidate = IoPath.Combine(dir, key + ext);
                if (File.Exists(candidate))
                {
                    img = key + ext;
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(img))
        {
            return null;
        }
        if (img.StartsWith("/files/"))
        {
            return img; // 原版或其他 /files 路径，直接引用
        }
        string baseName = IoPath.GetFileNameWithoutExtension(img).ToLowerInvariant();
        string ext2 = IoPath.GetExtension(img).ToLowerInvariant();
        return "/files/quest/icon/aster/" + baseName + (string.IsNullOrEmpty(ext2) ? ".jpg" : ext2);
    }

    // 章节任务（story1/story2）简介笔记：tasks_config 的 chapterNotes 优先；未配置（null）时回退到代码默认文本。
    private (string started, string success) ResolveChapterNotes(string configKey, string defaultStarted, string defaultSuccess)
    {
        string started = defaultStarted;
        string success = defaultSuccess;
        if (_questConfig != null && _questConfig.Quests.TryGetValue(configKey, out QuestConfig? qc) && qc.ChapterNotes != null)
        {
            if (qc.ChapterNotes.Started != null) started = qc.ChapterNotes.Started;
            if (qc.ChapterNotes.Success != null) success = qc.ChapterNotes.Success;
        }
        return (started, success);
    }

    private void ApplyQuestFields(string key, Quest quest)
    {
        if (_questConfig == null || !_questConfig.Quests.TryGetValue(key, out QuestConfig? qc))
        {
            return;
        }

        // v4.2.1：Name/Description/Note 与消息字段一样必须保持本地化键（原版结构如此）。
        // 客户端按自己的语言从 locale 表解析这些键；此前把 config 的中文直接写进模板字段，
        // 导致任务名/描述/备注内联中文，切语言无效。config 的中文主档经 ApplyLocales 进入
        // "ch" locale 字典，文本照常生效且可被 data/locales/<lang>.json 按语言覆盖。
        if (qc.Conditions != null) ApplyConditionValues(quest, qc.Conditions);
        if (qc.Rewards != null) ApplyRewardValues(quest, qc.Rewards);
        // v2.56：preQuests —— config 里配置的任务前置，替换代码默认的 AvailableForStart
        if (qc.PreQuests != null && quest.Conditions != null)
        {
            quest.Conditions.AvailableForStart = new List<QuestCondition>();
            for (int i = 0; i < qc.PreQuests.Count; i++)
            {
                string? preQid = ResolveDialogQuestId(qc.PreQuests[i]);
                if (preQid == null)
                {
                    _logger.Warning("[Aster] preQuests 未知任务 key: " + qc.PreQuests[i] + " (任务 " + key + ")");
                    continue;
                }
                string condId = "65a00000000000000000e" + (_preCondCounter++).ToString("x3");
                quest.Conditions.AvailableForStart.Add(QuestStatusCondition(condId, i, preQid, QuestStatusEnum.Success));
            }
            Detail("[Aster] preQuests applied for " + key + ": " + string.Join(",", qc.PreQuests));
        }
        string? questImage = ResolveQuestImage(key, qc);
        if (questImage != null) quest.Image = questImage;
        // v4.2.1：changeQuestMessageText 同样走本地化键（原版即键），文本在 locale 字典里按语言解析
        quest.ChangeQuestMessageText = (string)quest.Id + " changeQuestMessageText";
        QuestConfigApplied("[Aster] Applied quest config: " + key);
    }

    private void ApplyConditionValues(Quest quest, QuestConditionsConfig cond)
    {
        void ApplySlot(List<QuestCondition>? list, Dictionary<string, double>? overrides)
        {
            if (overrides == null || list == null) return;
            foreach (KeyValuePair<string, double> kv in overrides)
            {
                string resolvedId = ResolveCondId(kv.Key);
                foreach (QuestCondition c in list)
                {
                    if (c.Id == new MongoId(resolvedId))
                    {
                        c.Value = kv.Value;
                        break;
                    }
                }
            }
        }
        ApplySlot(quest.Conditions?.AvailableForFinish, cond.Finish);
        ApplySlot(quest.Conditions?.AvailableForStart, cond.Start);
    }

    private void ApplyRewardValues(Quest quest, QuestRewardsConfig rewards)
    {
        ApplyRewardSlot(quest.Rewards, "Started", rewards.Started);
        ApplyRewardSlot(quest.Rewards, "Success", rewards.Success);
    }

    private void ApplyRewardSlot(Dictionary<string, List<Reward>>? rewards, string slot, RewardValueConfig? cfg)
    {
        if (cfg == null || rewards == null || !rewards.TryGetValue(slot, out List<Reward>? list)) return;

        if (cfg.Exp.HasValue)
            foreach (Reward r in list) if (r.Type == RewardType.Experience) { r.Value = cfg.Exp.Value; break; }
        if (cfg.Standing.HasValue)
            foreach (Reward r in list) if (r.Type == RewardType.TraderStanding) { r.Value = cfg.Standing.Value; break; }
        if (cfg.Rub.HasValue)
            foreach (Reward r in list) if (r.Type == RewardType.Item && r.Target == RubTpl) { r.Value = cfg.Rub.Value; break; }
        if (cfg.Items != null)
            foreach (ItemCountConfig ic in cfg.Items)
                foreach (Reward r in list)
                    if (r.Type == RewardType.Item && r.Target == ic.Template) { r.Value = ic.Count; break; }
    }

    private static string QuestKeyFromTemplate(string q)
    {
        return q switch
        {
            Quest0Id => "q0",
            Quest134Id => "q134",
            Quest1Id => "q1",
            Quest25Id => "q25",
            Quest3Id => "q3",
            Quest4Id => "q4",
            Quest5Id => "q5",
            Quest6Id => "q6",
            Quest65Id => "q65",
            Quest7Id => "q7",
            Quest8Id => "q8",
            Quest9Id => "q9",
            Quest10Id => "q10",
            Quest11Id => "q11",
            Quest105Id => "q105",
            Quest115Id => "q115",
            Quest12Id => "q12",
            Quest13Id => "q13",
            Quest45Id => "q45",
            Quest55Id => "q55",
            Quest88Id => "q88",
            Quest99Id => "q99",
            Quest131Id => "q131",
            Quest135CleanId => "q135",
            Quest1422Id => "q1422",
            Quest133Id => "q133",
            Quest14Id => "q14",
            QuestStory1Id => "story1",
            QuestStory2Id => "story2",
            QuestStory3Id => "story3",
            QuestStory4Id => "story4",
            QuestStory5Id => "story5",
            QuestStory6Id => "story6",
            QuestStory7Id => "story7",
            QuestStory8Id => "story8",
            QuestStory9Id => "story9",
            QuestStory10Id => "story10",
            Quest145Id => "q145",
            Quest15RitualId => "q150",
            Quest16Id => "q16",
            Quest17Id => "q17",
            Quest18Id => "q18",
            Quest19Id => "q19",
            Quest21Id => "q21",
            Quest24Id => "q24",
            Quest25MedId => "q25m",
            Quest26Id => "q26",
            Quest27Id => "q27",
            Quest75Id => "q75",
            Quest28Id => "q28",
            Quest29Id => "q29",
            Quest30Id => "q30",
            Quest31Id => "q31",
            Quest33Id => "q33",
            Quest34Id => "q34",
            Quest35Id => "q35",
            Quest36Id => "q36",
            Quest37Id => "q37",
            Quest38Id => "q38",
            Quest39Id => "q39",
            Quest40Id => "q40",
            Quest41Id => "q41",
            Quest42Id => "q42",
            Quest43Id => "q43",
            QuestStory11Id => "story11",
            QuestStory12Id => "story12",
            QuestStory13Id => "story13",
            QuestStory14Id => "story14",
            QuestStory15Id => "story15",
            QuestStory16Id => "story16",
            // 12.27 本地化接口：章节/篇章入口与 7 个结局对话任务此前未进映射表，导致 locale 查找键为 ""
            QuestChapterId => "chapter",
            QuestStarterId => "chapter_starter",
            QuestChapter2Id => "chapter2",
            QuestStarter2Id => "chapter2_starter",
            Quest250Id => "q250",
            Quest251Id => "q251",
            Quest252Id => "q252",
            Quest253Id => "q253",
            Quest263Id => "q263",
            Quest262Id => "q262",
            Quest260Id => "q260",
            _ => ""
        };
    }

    // ==================== v4.2.0：data/locales/<lang>.json 独立语言文件 ====================
    // 中文主档仍以代码默认值 + tasks_config.json 为准；本目录下的 en.json/ru.json 等文件在启动时加载，
    // 按语言覆盖任务/物品/商人/对话文本。键不存在时回落中文主档，不影响已有行为。

    // 12.27：改为静态，供嵌套的 EndingLocalizationPatch（无实例）读取 ending 译文
    private static readonly Dictionary<string, AsterLocaleFile> _localeFiles = new(StringComparer.OrdinalIgnoreCase);

    private void LoadLocaleFiles(string modFolder)
    {
        _localeFiles.Clear();
        string dir = IoPath.Combine(modFolder, "data", "locales");
        if (!Directory.Exists(dir))
        {
            Detail("[Aster] Locale files: no data/locales directory, using Chinese master for all languages");
            return;
        }
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip };
        foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
        {
            string name = IoPath.GetFileNameWithoutExtension(file);
            if (name.StartsWith("_") || name.Length == 0 || name is "ch" or "zh")
            {
                continue;
            }
            try
            {
                AsterLocaleFile? lf = JsonSerializer.Deserialize<AsterLocaleFile>(File.ReadAllText(file), opts);
                if (lf == null)
                {
                    continue;
                }
                _localeFiles[name] = lf;
                Detail("[Aster] Locale file loaded: " + name + " (quests=" + (lf.Quests?.Count ?? 0)
                    + ", items=" + (lf.Items?.Count ?? 0) + ", dialogs=" + (lf.Dialogs?.Count ?? 0) + ")");
            }
            catch (Exception ex)
            {
                _logger.Warning("[Aster] Locale file parse failed: " + name + " — " + ex.Message);
            }
        }
        if (_localeFiles.Count == 0)
        {
            Detail("[Aster] Locale files: none found in data/locales");
        }
    }

    private static AsterLocaleFile? GetLocaleFile(string lang)
    {
        return _localeFiles.TryGetValue(lang, out AsterLocaleFile? lf) ? lf : null;
    }

    // 12.27 本地化接口：结局文本覆盖按「结局 id」查，查不到再按原版 SystemName 查；缺字段/空串回落中文默认
    private static EndingLocaleOverride? GetEndingLocaleOverride(string lang, string endingId, string systemName)
    {
        AsterLocaleFile? lf = GetLocaleFile(lang);
        if (lf?.Endings == null)
        {
            return null;
        }
        if (lf.Endings.TryGetValue(endingId, out EndingLocaleOverride? ov) && ov != null)
        {
            return ov;
        }
        if (lf.Endings.TryGetValue(systemName, out ov) && ov != null)
        {
            return ov;
        }
        return null;
    }

    private static string LocaleTextOr(string? localized, string fallback)
    {
        return string.IsNullOrWhiteSpace(localized) ? fallback : localized!;
    }
    // v4.3.0：寄卖供货配置（data/supply_config.json，缺省即启用）
    private void LoadSupplyConfig(string modFolder)
    {
        TraderAccess.SupplyDataDir = IoPath.Combine(modFolder, "supply_data");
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
                SupplyConfigFile? f = JsonSerializer.Deserialize<SupplyConfigFile>(File.ReadAllText(p), new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip });
                if (f != null)
                {
                    enabled = f.Enabled ?? true;
                    if (f.BuybackPriceMultiplier is double m && m > 0)
                    {
                        mult = m;
                    }
                    if (f.StockMultiplier is double sm && sm > 0)
                    {
                        stockMult = sm;
                    }
                    if (f.MaxEntriesPerProfile is int n && n > 0)
                    {
                        maxEntries = n;
                    }
                    blacklist = f.BlacklistTpls ?? new List<string>();
                }
                Detail("[Aster] 寄卖供货配置载入: enabled=" + enabled + ", 回购价×" + mult.ToString("0.##") + ", 回供库存×" + stockMult.ToString("0.##") + ", 寄卖位上限 " + maxEntries + ", 自定义黑名单 " + blacklist.Count + " 项");
            }
            else
            {
                Detail("[Aster] supply_config.json 缺失，寄卖供货使用默认配置");
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] supply_config.json 解析失败，使用默认配置: " + ex.Message);
        }
        TraderAccess.SupplyEnabled = enabled;
        TraderAccess.SupplyBuybackMultiplier = mult;
        TraderAccess.SupplyStockMultiplier = stockMult;
        TraderAccess.SupplyMaxEntries = maxEntries;
        TraderAccess.SupplyBlacklistTpls = blacklist;
    }


    // 任务 locale 覆盖：按键替换标准槽位/条件文本，再按“中文值→译文”回退替换派生键（章节笔记、省略号等）
    private Dictionary<string, string> OverlayQuestLocale(string lang, string questKey, string q, Dictionary<string, string> dict)
    {
        AsterLocaleFile? lf = GetLocaleFile(lang);
        QuestLocaleOverride? section = (lf?.Quests != null && lf.Quests.TryGetValue(questKey, out QuestLocaleOverride? qs)) ? qs : null;
        var zhToNew = new Dictionary<string, string>();
        if (section != null)
        {
            foreach ((string field, string? val) in new[]
            {
                ("name", section.Name), ("description", section.Description), ("note", section.Note),
                ("startedMessageText", section.StartedMessageText), ("successMessageText", section.SuccessMessageText),
                ("failMessageText", section.FailMessageText)
            })
            {
                if (string.IsNullOrEmpty(val))
                {
                    continue;
                }
                string localeKey = q + " " + field;
                if (dict.TryGetValue(localeKey, out string? zhVal) && zhVal != null)
                {
                    zhToNew[zhVal] = val;
                }
                dict[localeKey] = val;
            }
            // 12.27 本地化接口：章节笔记（chapterNotes.started / success）覆盖。
            // 真实 locale 键是 "<noteId> questNoteText"，中文主档来自 tasks_config 的 chapterNotes；
            // 这里把中文笔记原文 → 译文放进内容替换表，同时覆盖 questNoteText 与同文 description。
            if (section.ChapterNotes != null && _questConfig != null
                && _questConfig.Quests.TryGetValue(questKey, out QuestConfig? noteCfg) && noteCfg.ChapterNotes != null)
            {
                string? zhStarted = noteCfg.ChapterNotes.Started;
                if (!string.IsNullOrWhiteSpace(section.ChapterNotes.Started) && !string.IsNullOrWhiteSpace(zhStarted))
                {
                    zhToNew[zhStarted!] = section.ChapterNotes.Started!;
                }
                string? zhSuccess = noteCfg.ChapterNotes.Success;
                if (!string.IsNullOrWhiteSpace(section.ChapterNotes.Success) && !string.IsNullOrWhiteSpace(zhSuccess))
                {
                    zhToNew[zhSuccess!] = section.ChapterNotes.Success!;
                }
            }
            if (section.ConditionTexts != null)
            {
                foreach (KeyValuePair<string, string> kv in section.ConditionTexts)
                {
                    if (string.IsNullOrWhiteSpace(kv.Value))
                    {
                        continue;
                    }
                    string resolved = ResolveCondId(kv.Key);
                    if (dict.TryGetValue(resolved, out string? zhVal2) && zhVal2 != null)
                    {
                        zhToNew[zhVal2] = kv.Value;
                    }
                    dict[resolved] = kv.Value;
                }
            }
        }
        if (lf?.Misc != null)
        {
            if (!string.IsNullOrEmpty(lf.Misc.Ellipsis)) zhToNew["……"] = lf.Misc.Ellipsis;
            if (!string.IsNullOrEmpty(lf.Misc.ChangeQuestMessageText)) zhToNew["任务已更新。"] = lf.Misc.ChangeQuestMessageText;
            if (!string.IsNullOrEmpty(lf.Misc.Quit)) zhToNew["离开"] = lf.Misc.Quit;
        }
        if (zhToNew.Count > 0)
        {
            foreach (KeyValuePair<string, string> kv in dict.ToList())
            {
                if (kv.Value != null && zhToNew.TryGetValue(kv.Value, out string? rep) && rep != kv.Value)
                {
                    dict[kv.Key] = rep;
                }
            }
        }
        return dict;
    }

    private string EllipsisFor(string lang)
    {
        return GetLocaleFile(lang)?.Misc?.Ellipsis ?? "……";
    }

    // 对话 locale 覆盖：origin 记录每条台词的来源（nodes.<节点>.A/P / options.<节点>.<序号> / fields.<字段>），
    // 有语言文件时按来源替换，无对应条目或无文件时保持中文主档。
    private Dictionary<MongoId, string> OverlayDialogLoc(string dialogKey, Dictionary<MongoId, string> zhLoc,
        Dictionary<MongoId, string> origins, string lang)
    {
        AsterLocaleFile? lf = GetLocaleFile(lang);
        DialogLocaleSection? section = (lf?.Dialogs != null && lf.Dialogs.TryGetValue(dialogKey, out DialogLocaleSection? ds)) ? ds : null;
        if (section == null && (lf?.Misc?.Quit == null))
        {
            return zhLoc;
        }
        var result = new Dictionary<MongoId, string>();
        foreach (KeyValuePair<MongoId, string> kv in zhLoc)
        {
            string? rep = null;
            if (section != null && origins.TryGetValue(kv.Key, out string? token))
            {
                string[] parts = token.Split('.');
                if (parts.Length == 3 && parts[0] == "nodes" && section.Nodes != null
                    && section.Nodes.TryGetValue(parts[1], out DialogTextOverride? nodeText))
                {
                    rep = parts[2] == "A" ? nodeText.A : nodeText.P;
                }
                else if (parts.Length == 3 && parts[0] == "options" && section.Options != null
                    && section.Options.TryGetValue(parts[1], out Dictionary<string, string>? optMap))
                {
                    optMap.TryGetValue(parts[2], out rep);
                }
                else if (parts.Length == 2 && parts[0] == "fields" && section.Fields != null)
                {
                    section.Fields.TryGetValue(parts[1], out rep);
                }
            }
            if (rep == null && kv.Value == "离开" && !string.IsNullOrEmpty(lf?.Misc?.Quit))
            {
                rep = lf!.Misc!.Quit;
            }
            result[kv.Key] = rep ?? kv.Value;
        }
        return result;
    }

    private void ApplyLocales(string key, Dictionary<string, string> conditionTexts, Dictionary<string, string> zhTexts)
    {
        if (_questConfig == null || !_questConfig.Quests.TryGetValue(key, out QuestConfig? qc))
        {
            return;
        }

        if (qc.ConditionTexts != null)
            foreach (KeyValuePair<string, string> kv in qc.ConditionTexts) conditionTexts[ResolveCondId(kv.Key)] = kv.Value;
        if (qc.Name != null) zhTexts["name"] = qc.Name;
        if (qc.Description != null) zhTexts["description"] = qc.Description;
        if (qc.Note != null) zhTexts["note"] = qc.Note;
        if (qc.StartedMessageText != null) zhTexts["startedMessageText"] = qc.StartedMessageText;
        if (qc.SuccessMessageText != null) zhTexts["successMessageText"] = qc.SuccessMessageText;
        if (qc.FailMessageText != null) zhTexts["failMessageText"] = qc.FailMessageText;
    }

    // 允许 JSON 里用 C16 / D5 / K3 这类符号键引用运行时生成的条件/奖励 ID；传入已是完整 ID 时原样返回
    private static string ResolveCondId(string key)
    {
        if (!string.IsNullOrEmpty(key) && key.Length >= 2)
        {
            char prefix = key[0];
            if (prefix == 'C' || prefix == 'D' || prefix == 'K' || prefix == 'E' || prefix == 'P' || prefix == 'G' || prefix == 'Q' || prefix == 'R')
            {
                if (int.TryParse(key.Substring(1), out int idx))
                {
                    if (prefix == 'C' && idx < C.Length) return C[idx];
                    if (prefix == 'D' && idx < D.Length) return D[idx];
                    if (prefix == 'K' && idx < K.Length) return K[idx];
                    if (prefix == 'E' && idx < E.Length) return E[idx];
                    if (prefix == 'P' && idx < P.Length) return P[idx];
                    if (prefix == 'G' && idx < G.Length) return G[idx];
                    if (prefix == 'Q' && idx < Q.Length) return Q[idx];
                    if (prefix == 'R' && idx < R.Length) return R[idx];
                }
            }
        }
        return key;
    }

    // data/locales/<lang>.json 的各分区 schema（键大小写不敏感；缺字段 = 回落中文主档）
    private class AsterLocaleFile
    {
        public TraderLocale? Trader { get; set; }
        public MiscLocale? Misc { get; set; }
        public Dictionary<string, QuestLocaleOverride>? Quests { get; set; }
        public Dictionary<string, ItemLocaleOverride>? Items { get; set; }
        public Dictionary<string, DialogLocaleSection>? Dialogs { get; set; }
        // 12.27 本地化接口：成就（key=成就 id）与结局（key=结局 id，或原版 SystemName）
        public Dictionary<string, AchievementLocaleOverride>? Achievements { get; set; }
        public Dictionary<string, EndingLocaleOverride>? Endings { get; set; }
    }

    private class AchievementLocaleOverride
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
    }

    private class EndingLocaleOverride
    {
        public string? Name { get; set; }
        public string? Caption { get; set; }
        public string? Description { get; set; }
    }

    private class TraderLocale
    {
        public string? Location { get; set; }
        public string? Description { get; set; }
        public string? InsuranceStart { get; set; }
        public string? InsuranceFound { get; set; }
        public string? InsuranceFailed { get; set; }
        public string? VisitInviteMessage { get; set; }
    }

    private class MiscLocale
    {
        public string? ChangeQuestMessageText { get; set; }
        public string? Ellipsis { get; set; }
        public string? Quit { get; set; }
    }

    private class QuestLocaleOverride
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? Note { get; set; }
        public string? StartedMessageText { get; set; }
        public string? SuccessMessageText { get; set; }
        public string? FailMessageText { get; set; }
        public Dictionary<string, string>? ConditionTexts { get; set; }
        // 12.27 本地化接口：章节笔记 started/success（原先文件里已有 chapterNotes 但类没有该属性，会被忽略）
        public ChapterNotesLocale? ChapterNotes { get; set; }
    }

    private class ChapterNotesLocale
    {
        public string? Started { get; set; }
        public string? Success { get; set; }
    }

    private class ItemLocaleOverride
    {
        public string? Name { get; set; }
        public string? ShortName { get; set; }
        public string? Description { get; set; }
        public string? NotePage1 { get; set; }
        public string? NotePage2 { get; set; }
        public string? NotePage3 { get; set; }
        public string? NotePage4 { get; set; }
        public string? NotePage5 { get; set; }
        public string? NotePage6 { get; set; }
    }

    private class DialogLocaleSection
    {
        public Dictionary<string, DialogTextOverride>? Nodes { get; set; }
        public Dictionary<string, Dictionary<string, string>>? Options { get; set; }
        public Dictionary<string, string>? Fields { get; set; }
    }

    private class DialogTextOverride
    {
        public string? A { get; set; }
        public string? P { get; set; }
    }

    private class QuestConfigFile
    {
        public Dictionary<string, QuestConfig> Quests { get; set; } = new();
        public TraderTextsConfig? TraderTexts { get; set; }
        // v2.37：items/dialogs 已拆分至 items_config.json / dialogs_config.json，运行时合并进本对象
        public Dictionary<string, ItemLocalesConfig>? Items { get; set; }
        public Dictionary<string, DialogGraphConfig>? Dialogs { get; set; }
    }

    // v4.3.0：寄卖供货配置（data/supply_config.json）
    private class SupplyConfigFile
    {
        public bool? Enabled { get; set; }
        public double? BuybackPriceMultiplier { get; set; }
        public double? StockMultiplier { get; set; }
        public int? MaxEntriesPerProfile { get; set; }
        public List<string>? BlacklistTpls { get; set; }
    }

    private class ItemConfigFile
    {
        public Dictionary<string, ItemLocalesConfig>? Items { get; set; }
        // v2.44：商店限购配置（键=货架条目 id；值=数字 或 {"limit":N}）
        public Dictionary<string, System.Text.Json.JsonElement>? ShopLimits { get; set; }
        // v4.9.10：好感限购倍率阶梯（缺省用内置 0/3.6/9.8/999 → 1x/2x/3x/4x）
        public LoyaltyMultipliersConfig? LoyaltyMultipliers { get; set; }
        // v3.7.2：商店补货间隔（秒），缺省 7200（2小时）
        public ShopResupplyConfig? ShopResupply { get; set; }
    }

    private class LoyaltyMultipliersConfig
    {
        public List<LoyaltyMultiplierLevel>? Levels { get; set; }
    }

    private class LoyaltyMultiplierLevel
    {
        public double MinStanding { get; set; }
        public double Mult { get; set; } = 1.0;
    }

    private class ShopResupplyConfig
    {
        public int? SecondsMin { get; set; }
        public int? SecondsMax { get; set; }
    }

    private class DialogConfigFile
    {
        public Dictionary<string, DialogGraphConfig>? Dialogs { get; set; }
    }

    // 对话任务节点图：显式节点 + 显式跳转，服务器启动时硬校验（格式说明见 dialogs_config.json 顶部）
    public class DialogGraphConfig
    {
        public string? Start { get; set; }                              // 入口节点
        public Dictionary<string, DialogNodeConfig>? Nodes { get; set; } // 节点表
    }

    public class DialogNodeConfig
    {
        public string? A { get; set; }             // Aster 台词
        public string? P { get; set; }             // 玩家台词（quit 节点可自定义离开按钮文本）
        public string? Next { get; set; }          // 下一节点（a/p 节点必填）
        public List<DialogOptionConfig>? Options { get; set; } // 选项组（组内选项共享同一状态号）
        public bool Quit { get; set; }             // 离开节点
        public bool Complete { get; set; }         // 完成本对话任务（自动接取+置完成变量，双变体）
        public string? CompleteQuest { get; set; } // 完成指定任务（任务 key，如 "q26bad"）
        public List<string>? Set { get; set; }     // 附带 Profile 变量，如 "q26good=1"
        public string? Qs { get; set; }            // 任务状态门控，如 "story8=Started"（多状态用 | 分隔）
    }

    public class DialogOptionConfig
    {
        public string? P { get; set; }       // 选项文本
        public string? Next { get; set; }    // 跳转目标节点
        public bool Quit { get; set; }       // 离开选项
        public string? Accept { get; set; }  // 同时接取指定任务（自动生成已接/未接双变体）
        public string? Qs { get; set; }      // 任务状态门控
        public string? NeedVar { get; set; } // 12.24：选项 Profile 变量门控（原始 24 位变量 id，如 65a…0442）
        public double? NeedVarValue { get; set; } // 期望值，默认 1
        public string? NeedVarOp { get; set; }    // 比较符，默认 "=="
        public List<string>? Set { get; set; }    // 12.24：选中后写入的 Profile 变量（"变量名=整数" 或 "65a…=整数"）
    }

    // tasks_config.json -> traderTexts：Aster 作为商人的各类基础文本，用户可直接改配置文件
    // （地点/简介 = 商人面板文字；insuranceStart/Found/Failed = 保险消息；visit* = 访问对话菜单文本）
    public class TraderTextsConfig
    {
        public string? Location { get; set; }
        public string? Description { get; set; }
        public string? InsuranceStart { get; set; }
        public string? InsuranceFound { get; set; }
        public string? InsuranceFailed { get; set; }
        public string? VisitChatPlayer { get; set; }
        public string? VisitChatAster { get; set; }
        public string? VisitShopPlayer { get; set; }
        public string? VisitShopAster { get; set; }
        public string? VisitQuestPlayer { get; set; }
        public string? VisitQuestNew { get; set; }
        public string? VisitQuestNone { get; set; }
        public string? VisitInviteMessage { get; set; }
    }

    // tasks_config.json -> items：物品名称/短名/描述覆盖，只需中文时可只写 ch
    private class ItemLocalesConfig
    {
        public ItemLocaleLang? Ch { get; set; }
        // v4.2.4：非中文翻译不再走 json（json 只保留 ch 主档），en/ru 一律来自 data/locales 语言文件
        // v2.48：物品模板属性覆盖（键=模板属性名，值=数值/布尔/字符串），启动时反射应用到模板
        public Dictionary<string, System.Text.Json.JsonElement>? Props { get; set; }
        // v4.7.2：是否把该物品注册进游戏内手册(F1)。默认 false=不注册（原版行为，图标不现场重渲）。
        // 只有真正会触发 "node for item id ... is null" 的物品才单独置 true，别全开。
        public bool? AddToHandbook { get; set; }
        // 手册价格（卢布）：不写或 0 = 原行为（Price 恒 0，无货值）；写正数则手册条目按该价，卖出给 Leaf 时按此估价
        public double? HandbookPrice { get; set; }
    }

    private class ItemLocaleLang
    {
        public string? Name { get; set; }
        public string? ShortName { get; set; }
        public string? Description { get; set; }
        // v3.5：可阅读笔记多页（每页写入 <tpl>_Note_Page{N}_Text1）
        public string? NotePage1 { get; set; }
        public string? NotePage2 { get; set; }
        public string? NotePage3 { get; set; }
        public string? NotePage4 { get; set; }
        public string? NotePage5 { get; set; }
        public string? NotePage6 { get; set; }
    }

    private class QuestConfig
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? Note { get; set; }
        public string? StartedMessageText { get; set; }
        public string? SuccessMessageText { get; set; }
        public string? FailMessageText { get; set; }
        // 章节任务（story1/story2）专属：主线章节卡片上显示的简介文本（对应 MainQuestNote 的 questNoteText）。
        // Started = 该 story 进行中显示的笔记；Success = 该 story 完成后显示的笔记。
        public ChapterNotesConfig? ChapterNotes { get; set; }
        // 任务图片：填原版路径（/files/quest/icon/xxx.jpg）直接引用；填文件名（如 q10.jpg）则从 data/questimages/ 加载；不填用默认图。
        public string? Image { get; set; }
        public Dictionary<string, string>? ConditionTexts { get; set; }
        public QuestConditionsConfig? Conditions { get; set; }
        public QuestRewardsConfig? Rewards { get; set; }
        // 任务前置：完成这些任务 key（如 "q43"）才能接此任务。配置后将替换代码里的默认前置（AvailableForStart）。
        public List<string>? PreQuests { get; set; }
    }

    private class ChapterNotesConfig
    {
        public string? Started { get; set; }
        public string? Success { get; set; }
    }

    private class QuestConditionsConfig
    {
        public Dictionary<string, double>? Finish { get; set; }
        public Dictionary<string, double>? Start { get; set; }
    }

    private class QuestRewardsConfig
    {
        public RewardValueConfig? Started { get; set; }
        public RewardValueConfig? Success { get; set; }
    }

    private class RewardValueConfig
    {
        public double? Exp { get; set; }
        public double? Standing { get; set; }
        public double? Rub { get; set; }
        public List<ItemCountConfig>? Items { get; set; }
    }

    private class ItemCountConfig
    {
        public string Template { get; set; } = "";
        public double Count { get; set; }
    }

    // ==================== 条件辅助 ====================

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
            // v2.29：上交条件按调用点的原设定保留 FiR 要求（v2.29 曾误改，已恢复）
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

    private static Quest NewAsterQuest()
    {
        return new Quest
        {
            Id = new MongoId(),
            CanShowNotificationsInGame = true,
            Conditions = new QuestConditionTypes
            {
                AvailableForStart = new List<QuestCondition>(),
                AvailableForFinish = new List<QuestCondition>(),
                Fail = new List<QuestCondition>()
            },
            Description = "",
            FailMessageText = "",
            Name = "",
            Note = "",
            TraderId = new MongoId(TraderId),
            Location = "any",
            Image = "/files/quest/icon/default.jpg",
            Type = QuestTypeEnum.Completion,
            IsKey = false,
            Restartable = false,
            InstantComplete = true,
            SecretQuest = false,
            StartedMessageText = "",
            SuccessMessageText = "",
            DeclinePlayerMessage = "",
            CompletePlayerMessage = "",
            Status = QuestStatusEnum.AvailableForStart,
            ChangeQuestMessageText = "",
            Side = "Pmc",
            ProgressSource = "eft",
            RankingModes = new List<string>(),
            GameModes = new List<string>(),
            ArenaLocations = new List<string>()
        };
    }

    // 主界面消息中心 Lobby 访问邀请（对话任务可接取时出现）；不写文案，消息正文留空。
    private static QuestMailSettings NewLobbyInvite(string dialogElementId)
    {
        return new QuestMailSettings
        {
            IsEnabled = true,
            FromTraderId = new MongoId(TraderId),
            EntryPoint = "InLobby",
            DialogueId = new MongoId(dialogElementId),
            DialogueTraderId = new MongoId(TraderId),
            WhileAvailableMessageText = ""
        };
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

    private static QuestCondition LevelCondition(string id, int index, int level)
    {
        return new QuestCondition
        {
            Id = new MongoId(id),
            Index = index,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            Value = (double)level,
            CompareMethod = ">=",
            Type = null,
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = true,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "Level",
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

    private static QuestCondition PrestigeLevelCondition(string id, int index, int prestigeLevel)
    {
        return new QuestCondition
        {
            Id = new MongoId(id),
            Index = index,
            DynamicLocale = false,
            GlobalQuestCounterId = "",
            VisibilityConditions = new List<VisibilityCondition>(),
            ParentId = "",
            Value = (double)prestigeLevel,
            CompareMethod = ">=",
            Type = null,
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = true,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "PrestigeLevel",
            CompleteInSeconds = 0.0,
            IsNotGroupProgress = false,
            Properties = new QuestConditionProperties
            {
                Index = index,
                DynamicLocale = false,
                VisibilityConditions = new List<object>(),
                GlobalQuestCounterId = "",
                ParentId = ""
            },
            ExtensionData = new Dictionary<string?, object?> { ["gameMode"] = "pve" }
        };
    }

    private static QuestCondition CounterCondition(string id, int index, string counterId, List<QuestConditionCounterCondition> subs, double value)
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
            Type = "Completion",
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

    // 马拉松失败条件：外层 CounterCreator + 内部 Discover（任一非转移结局即清零）
    private static QuestCondition FailCounterCondition(string id, int index, string counterId, List<QuestConditionCounterCondition> subs, double value)
    {
        QuestCondition c = CounterCondition(id, index, counterId, subs, value);
        c.Type = "Discover";
        c.IsNecessary = false;
        return c;
    }

    private static QuestCondition FindItemCondition(string id, int index, string targetTpl, double value, bool onlyFoundInRaid)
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
            Type = null,
            Target = new ListOrT<string>(new List<string> { targetTpl }, null),
            // v2.29：一律不要求 FiR。原版约定：164 个以任务物品为目标的 FindItem 条件全部
            // onlyFoundInRaid=false（0 个例外）——任务物品的获取路径不会打 FiR 标记，
            // 条件带 FiR 就永远无法满足（此前依赖 SVM 的全局改写，SVM 关闭后全部卡死）。
            // onlyFoundInRaid 参数保留仅为兼容调用点，已不再使用。
            OnlyFoundInRaid = false,
            IncludeEquipment = true,
            DogtagLevel = 0,
            MinDurability = 0.0,
            MaxDurability = 100.0,
            IsEncoded = false,
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = true,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "FindItem",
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

    // 上交位（CompletableItem）：声明任务完成时需提交的物品；FindItem 子条件 parentId 指向它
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
            Type = null,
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

    // FindItem 重载：parentId 指向 CompletableItem 上交位（instantComplete 拾取即完成任务用）
    private static QuestCondition FindItemCondition(string id, int index, string targetTpl, double value, bool onlyFoundInRaid, string parentId)
    {
        QuestCondition c = FindItemCondition(id, index, targetTpl, value, onlyFoundInRaid);
        c.ParentId = parentId;
        c.Properties!.ParentId = parentId;
        return c;
    }

    // FindItem 重载：多个候选 tpl（列表任一凑够 value 份，如 q27 五种甜食凑 5 份）
    private static QuestCondition FindItemCondition(string id, int index, List<string> targetTpls, double value, bool onlyFoundInRaid)
    {
        QuestCondition c = FindItemCondition(id, index, targetTpls[0], value, onlyFoundInRaid);
        c.Target = new ListOrT<string>(targetTpls, null);
        return c;
    }

    // 全局 Profile 变量条件（GlobalVariableValue）：对话 SetVariable(saveScope=Profile) 置位后满足，可用于 AFS/AFF
    // 原版访问触发器的正确写法：VisitPlace 只能作为 CounterCreator 的 counter.conditions 子条件。
    // 直接作为 AvailableForFinish 顶层条件时客户端会立刻判定完成（q42/q43 计数器直接=1 的根因）。
    private static QuestConditionCounterCondition VisitPlaceSub(string id, string zoneId)
    {
        return new QuestConditionCounterCondition
        {
            Id = new MongoId(id),
            DynamicLocale = false,
            Target = new ListOrT<string>(null, zoneId),
            Value = 1.0,
            ConditionType = "VisitPlace"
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

    private static QuestCondition LocationTriggerCondition(string id, int index, string triggerId, bool necessary)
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
            Type = null,
            Target = new ListOrT<string>(null, triggerId),
            OneSessionOnly = false,
            IsResetOnConditionFailed = false,
            IsNecessary = necessary,
            DoNotResetIfCounterCompleted = false,
            ConditionType = "LocationTrigger",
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

    // 指定撤离点子条件：与原版任务/周常生成器同款（conditionType=ExitName + exitName，
    // exitName 取 location base.json exits[].Name，如街区黑车 "E7_car"）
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

    private static QuestConditionCounterCondition LocationSub(string id, string locationId)
    {
        return new QuestConditionCounterCondition
        {
            Id = new MongoId(id),
            DynamicLocale = false,
            Target = new ListOrT<string>(new List<string> { locationId }, null),
            ConditionType = "Location"
        };
    }

    private static QuestConditionCounterCondition LocationSubMulti(string id, params string[] locationIds)
    {
        return new QuestConditionCounterCondition
        {
            Id = new MongoId(id),
            DynamicLocale = false,
            Target = new ListOrT<string>(locationIds.ToList(), null),
            ConditionType = "Location"
        };
    }

    private static QuestConditionCounterCondition UseItemSub(string id, string itemTpl)
    {
        return new QuestConditionCounterCondition
        {
            Id = new MongoId(id),
            DynamicLocale = false,
            Target = new ListOrT<string>(new List<string> { itemTpl }, null),
            CompareMethod = ">=",
            Value = 1.0,
            ConditionType = "UseItem"
        };
    }

    private static QuestCondition HideoutAreaCondition(string id, int index, HideoutAreas areaType, int value)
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
            CompareMethod = ">=",
            AreaType = areaType,
            Type = null,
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

    // ==================== 奖励辅助 ====================

    private static Reward ExpReward(string id, double exp)
    {
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.Experience,
            Value = exp,
            Unknown = false,
            GameMode = new List<string>(),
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

    // v2.49：AssortmentUnlock 奖励——原版机制：任务奖励面板显示“商店解锁 XX”；
    // 实际解锁仍由 QuestAssort 驱动，此奖励仅用于奖励列表展示（与原版任务一致）
    private static Reward AssortUnlockReward(string id, string assortId, string tpl)
    {
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.AssortmentUnlock,
            Target = assortId,
            Items = new List<Item>
            {
                new Item { Id = new MongoId(assortId), Template = new MongoId(tpl) }
            },
            LoyaltyLevel = 1,
            TraderId = new StringOrInt(TraderId),
            Unknown = true,
            GameMode = new List<string>(),
                        IllustrationConfig = new IllustrationConfig { Image = "", BigImage = "", IsBigImage = false },
            IsHidden = false,
            IsImportant = false
        };
    }

    private static Reward ItemReward(string id, string template, double count)
    {
        return ItemReward(id, template, count, null, false);
    }

    private static Reward ItemReward(string id, string template, double count, bool unknown)
    {
        return ItemReward(id, template, count, null, unknown);
    }

    private static Reward ItemReward(string id, string template, double count, List<ItemPart>? parts, bool unknown = false)
    {
        var items = new List<Item>
        {
            new Item
            {
                Id = new MongoId(id),
                Template = new MongoId(template),
                Upd = new Upd
                {
                    StackObjectsCount = count
                }
            }
        };
        if (parts != null)
        {
            foreach (ItemPart part in parts)
            {
                ItemLocationOrIndex? partLoc = null;
                if (part.Location.HasValue) { partLoc = new ItemLocationOrIndex(part.Location.Value); }
                items.Add(new Item
                {
                    Id = new MongoId(part.Id),
                    Template = new MongoId(part.Template),
                    ParentId = part.ParentId == null ? null! : new MongoId(part.ParentId),
                    SlotId = part.SlotId,
                    Location = partLoc,
                    Upd = part.Stack > 0 ? new Upd { StackObjectsCount = part.Stack } : null
                });
            }
        }
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.Item,
            Value = count,
            Target = id,
            Items = items,
            Unknown = unknown,
            FindInRaid = true,
            GameMode = new List<string>(),
                        IllustrationConfig = new IllustrationConfig
            {
                Image = "",
                BigImage = "",
                IsBigImage = false
            },
            IsHidden = false,
            IsImportant = false,
            IsDeliverByMail = true
        };
    }

    private static Reward DeagleReward(string gunId, int mIdx)
    {
        string magId = M[mIdx * 5];
        string barrelId = M[mIdx * 5 + 1];
        string receiverId = M[mIdx * 5 + 3];
        return ItemReward(gunId, DesertEagleTpl, 1.0, new List<ItemPart>
        {
            new ItemPart { Id = barrelId, Template = DesertEagleBarrel, ParentId = gunId, SlotId = "mod_barrel" },
            new ItemPart { Id = M[mIdx * 5 + 2], Template = DesertEagleGrip, ParentId = gunId, SlotId = "mod_pistolgrip" },
            new ItemPart { Id = receiverId, Template = DesertEagleReceiver, ParentId = gunId, SlotId = "mod_reciever" },
            new ItemPart { Id = magId, Template = DesertEagleMag, ParentId = gunId, SlotId = "mod_magazine" },
            new ItemPart { Id = M[mIdx * 5 + 4], Template = Ammo50aeFmjB, ParentId = magId, SlotId = "cartridges", Location = 0, Stack = 7.0 },
            new ItemPart { Id = N[mIdx * 2 + 0], Template = DeagleFrontSight, ParentId = barrelId, SlotId = "mod_sight_front" },
            new ItemPart { Id = N[mIdx * 2 + 1], Template = DeagleRearSight, ParentId = receiverId, SlotId = "mod_sight_rear" }
        });
    }

    private class ItemPart
    {
        public string Id = null!;
        public string Template = null!;
        public string? ParentId;
        public string? SlotId;
        public int? Location;
        public double Stack;
    }

    private static Reward StandingReward(string id, string traderId, double value, bool unknown = false)
    {
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.TraderStanding,
            Value = value,
            Target = traderId,
            Unknown = unknown,
            GameMode = new List<string>(),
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

    // 2026-12-31：解锁商人（商店可进，原版 RewardType.TraderUnlock）
    private static Reward TraderUnlockReward(string id, string traderId)
    {
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.TraderUnlock,
            Target = traderId,
            Unknown = false,
            GameMode = new List<string>(),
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

    // 2026-12-31：解锁商人对话（可进入对话/Narrate，原版 RewardType.TraderDialogueUnlock）
    private static Reward TraderDialogueUnlockReward(string id, string traderId)
    {
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.TraderDialogueUnlock,
            Target = traderId,
            Unknown = false,
            GameMode = new List<string>(),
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

    // GlobalVariable 奖励：任务完成时写入档案变量，并把值放进同一响应的 ProfileChange.VariableValues，
    // 供后续任务的 GlobalVariableValue 条件使用（原版 RewardType.GlobalVariable 同款机制）。
    private static Reward GlobalVariableReward(string id, string variableId, double value)
    {
        return new Reward
        {
            Id = new MongoId(id),
            Type = RewardType.GlobalVariable,
            Value = value,
            Target = variableId,
            Unknown = false,
            GameMode = new List<string>(),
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

    // ==================== 本地化与结果 ====================

    private readonly Dictionary<string, string> _conditionLocaleOwners = new();

    private Dictionary<string, Dictionary<string, string>> QuestLocales(string q, Dictionary<string, string> conditionTexts, Dictionary<string, string> zhTexts)
    {
        string questKey = QuestKeyFromTemplate(q);
        ApplyLocales(questKey, conditionTexts, zhTexts);
        // 12.24：任务条件本地化 ID 唯一性检查，防止不同任务复用同一条件 ID 导致文案互相覆盖（q42/q135 04d2）
        foreach (string condKey in conditionTexts.Keys)
        {
            if (_conditionLocaleOwners.TryGetValue(condKey, out string? owner) && owner != questKey)
            {
                _logger?.Error($"[Aster] 条件ID冲突: {condKey} 同时被 {owner} 和 {questKey} 使用");
            }
            else
            {
                _conditionLocaleOwners[condKey] = questKey;
            }
        }
        Dictionary<string, string> ch = BuildLocaleDict(q, conditionTexts, zhTexts);
        // 12.27 本地化接口：en/ru 固定保留；其它语言只要 data/locales/<lang>.json 存在也一并生成覆盖
        Dictionary<string, Dictionary<string, string>> locales = new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = OverlayQuestLocale("en", questKey, q, new Dictionary<string, string>(ch)),
            ["ch"] = ch,
            ["ru"] = OverlayQuestLocale("ru", questKey, q, new Dictionary<string, string>(ch))
        };
        foreach (string lang in _localeFiles.Keys)
        {
            if (locales.ContainsKey(lang) || lang.Equals("ch", StringComparison.OrdinalIgnoreCase) || lang.Equals("zh", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            locales[lang] = OverlayQuestLocale(lang, questKey, q, new Dictionary<string, string>(ch));
        }
        return locales;
    }

    private static Dictionary<string, string> BuildLocaleDict(string q, Dictionary<string, string> conditionTexts, Dictionary<string, string> texts)
    {
        Dictionary<string, string> dict = new Dictionary<string, string>
        {
            [q + " name"] = texts["name"],
            [q + " description"] = texts["description"],
            [q + " note"] = texts["note"],
            [q + " startedMessageText"] = texts["startedMessageText"],
            [q + " successMessageText"] = texts["successMessageText"],
            [q + " failMessageText"] = texts["failMessageText"],
            [q + " acceptPlayerMessage"] = texts["acceptPlayerMessage"],
            [q + " declinePlayerMessage"] = texts["declinePlayerMessage"],
            [q + " completePlayerMessage"] = texts["completePlayerMessage"],
            [q + " changeQuestMessageText"] = texts["changeQuestMessageText"]
        };
        foreach (KeyValuePair<string, string> conditionText in conditionTexts)
        {
            dict[conditionText.Key] = conditionText.Value;
        }
        return dict;
    }

    private void LogQuestResult(CreateQuestResult result, string label)
    {
        if (!result.Success)
        {
            _logger.Warning("[Aster] Quest creation failed (" + label + "): " + string.Join("; ", result.Errors));
            return;
        }
        QuestCreated("[Aster] Quest created (" + label + "): " + (result.QuestId.HasValue ? (string)result.QuestId.Value : "n/a"));
    }

    private void AddTraderLocales(TraderBase baseJson)
    {
        string id = (string)baseJson.Id;
        string nickname = baseJson.Nickname ?? "Aster";
        // v2.35：地点/简介可由 tasks_config.json traderTexts.location / description 覆盖
        string location = _traderTexts.Location ?? baseJson.Location ?? "unknown";
        string fullName = baseJson.Name;
        string description = _traderTexts.Description ?? "一个穿着女仆装的安静少女，在塔科夫经营着一间小店。她似乎知道很多不为人知的事。";
        foreach (KeyValuePair<string, LazyLoad<GlobalLocaleDictionary>> item in _localeTable.Global)
        {
            string langCapture = item.Key;
            item.Value.AddTransformer(locale =>
            {
                if (locale == null)
                {
                    return locale;
                }
                // v4.2.0：商人面板文本按 data/locales/<lang>.json 覆盖；保险/访问邀请走模板键由客户端按语言解析
                AsterLocaleFile? lf = GetLocaleFile(langCapture);
                string locationFor = lf?.Trader?.Location ?? location;
                string descriptionFor = lf?.Trader?.Description ?? description;
                locale[id + " FullName"] = fullName;
                locale[id + " FirstName"] = "Aster";
                locale[id + " Nickname"] = nickname;
                locale[id + " Location"] = locationFor;
                locale[id + " Description"] = descriptionFor;
                locale[id + " insuranceStart"] = lf?.Trader?.InsuranceStart ?? _traderTexts.InsuranceStart ?? "";
                locale[id + " insuranceFound"] = lf?.Trader?.InsuranceFound ?? _traderTexts.InsuranceFound ?? "";
                locale[id + " insuranceFailed"] = lf?.Trader?.InsuranceFailed ?? _traderTexts.InsuranceFailed ?? "";
                locale[id + " visitInviteMessage"] = lf?.Trader?.VisitInviteMessage ?? _traderTexts.VisitInviteMessage ?? "";
                return locale;
            });
        }
    }

    private void RegisterAsterItemsInHandbook()
    {
        try
        {
            var hb = _templateTable.Handbook;
            if (hb?.Items == null)
            {
                _logger.Warning("[Aster] handbook table unavailable, skip adding Aster entries");
                return;
            }
            if (_questConfig?.Items == null || _questConfig.Items.Count == 0)
            {
                Detail("[Aster] handbook: 无物品配置，跳过手册注册");
                return;
            }

            // v4.7.5：只注册 items_trader.json / items_quest.json 里显式写了 "addToHandbook": true 的物品。
            // 不再按 65a 前缀扫（前缀里混了非 Aster 物品会误注册）。
            // 建映射：物品所属分类(_parent) → 该分类在原版手册里挂的 ParentId（按真实类型归类）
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

            int added = 0, already = 0, skipped = 0;
            foreach (var kv in _questConfig.Items)
            {
                if (kv.Value?.AddToHandbook != true) continue; // 未显式开启的不注册
                MongoId tplId;
                try { tplId = new MongoId(kv.Key); } catch { continue; }
                if (!_templateTable.Items.TryGetValue(tplId, out var tpl) || tpl?.Parent == null) { skipped++; continue; }
                if (hb.Items.Any(x => x.Id == tplId)) { already++; continue; }
                if (!parentToHbCat.TryGetValue(tpl.Parent, out MongoId cat)) { skipped++; continue; }

                // 仅修正 .50 AE FMJ Irina 的手册分类：归到原版 .50 AE 子弹分类，不改通用匹配逻辑。
                if (tplId == new MongoId("65a0000000000000000001b0"))
                {
                    cat = new MongoId("6b07fac1ac146f0f300aecdb");
                }

                // Price 默认恒为 0：只补手册条目（治 node 报错/笔记可见），不给货值、不喂跳蚤；
                // 配置了 handbookPrice 的物品（如太妃糖 150）按该价登记，卖出给 Leaf 时以此估价。
                hb.Items.Add(new HandbookItem
                {
                    Id = tplId,
                    ParentId = cat,
                    Price = kv.Value.HandbookPrice ?? 0.0
                });
                added++;
            }
            Detail("[Aster] handbook: 按 addToHandbook 注册 added " + added + ", already " + already + ", skipped(无对应分类) " + skipped);
        }
        catch (Exception ex)
        {
            _logger.Warning("[Aster] RegisterAsterItemsInHandbook failed: " + ex.Message);
        }
    }

    private void FixClobberedProps(string sourceTpl, string newId)
    {
        MongoId sourceKey = new MongoId(sourceTpl);
        MongoId newKey = new MongoId(newId);
        if (!_templateTable.Items.TryGetValue(sourceKey, out var source) || source.Properties == null)
        {
            _logger.Warning("[Aster] Cannot restore props for " + newId + ": source template not found: " + sourceTpl);
            return;
        }
        if (!_templateTable.Items.TryGetValue(newKey, out var created) || created.Properties == null)
        {
            _logger.Warning("[Aster] Cannot restore props: created item not found in template table: " + newId);
            return;
        }

        TemplateItemProperties src = source.Properties;
        TemplateItemProperties dst = created.Properties;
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
        Detail("[Aster] Restored clobbered value-type props for " + newId + " from " + sourceTpl);
    }
}
