using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Utils.Json;
using IoPath = System.IO.Path;

namespace LeafTrader;

/// <summary>
/// Leaf 对话任务节点图（211 沉默之人 / 216 疑问）+ 访问对话里的自动跳转入口。
/// 机制照 Aster 的 BuildDialogFromGraph：一个节点 = 一个状态号（BFS 分配）、a/p 自动推进、
/// options 组共享状态号、complete 生成「接取+置变量 / 仅置变量」双行、quit 生成离开按钮；
/// 对话内容放在 data/quest_dialogs.json（缺失时写出内置默认，改完重启生效）。
/// </summary>
public partial class LeafTraderLoad
{
    // ==================== 对话元素 id ====================
    // 任务 DialogueId = 元素 Id = 主变量 Id；splitter = StartPoints 的 key（SwitchDialog 的 SplitterNodeId）
    private const string Quest211DialogueId = LeafIdPrefix + "400";
    private const string Quest211SplitterId = LeafIdPrefix + "4a0";
    private const int Quest211LineFirst = 0x500;
    private const int Quest211LineLast = 0x5FF;

    private const string Quest216DialogueId = LeafIdPrefix + "4b0";
    private const string Quest216SplitterId = LeafIdPrefix + "4c0";
    private const int Quest216LineFirst = 0x600;
    private const int Quest216LineLast = 0x6FF;

    // v2.3.0 对话元素/行段（f4d0 起，每个任务占 8 个元素 id + 256 行 id）
    private const string Quest223DialogueId = LeafIdPrefix + "4d0";
    private const string Quest223SplitterId = LeafIdPrefix + "4d1";
    private const int Quest223LineFirst = 0x700;
    private const int Quest223LineLast = 0x7FF;

    private const string Quest225DialogueId = LeafIdPrefix + "4d8";
    private const string Quest225SplitterId = LeafIdPrefix + "4d9";
    private const int Quest225LineFirst = 0x800;
    private const int Quest225LineLast = 0x8FF;

    private const string Quest232DialogueId = LeafIdPrefix + "4e0";
    private const string Quest232SplitterId = LeafIdPrefix + "4e1";
    private const int Quest232LineFirst = 0xC00;
    private const int Quest232LineLast = 0xFFF;

    private const string Quest233DialogueId = LeafIdPrefix + "4e8";
    private const string Quest233SplitterId = LeafIdPrefix + "4e9";
    private const int Quest233LineFirst = 0xA00;
    private const int Quest233LineLast = 0xAFF;

    private const string Quest235DialogueId = LeafIdPrefix + "4f0";
    private const string Quest235SplitterId = LeafIdPrefix + "4f1";
    private const int Quest235LineFirst = 0xB00;
    private const int Quest235LineLast = 0xBFF;

    /// <summary>访问对话 state 0 自动跳转行的 id 起点（0a0 起；闲聊行保持 0f8 起）</summary>
    private const int VisitSwitchIdFirst = 0x0A0;

    /// <summary>下一条自动跳转行要用的 id（每条行占 3 个：台词 / 字幕 / 动作）</summary>
    private int _leafVisitSwitchIdNext = VisitSwitchIdFirst;

    /// <summary>跳转行台词（与 Aster 的自动入口同款占位）</summary>
    private const string VisitSwitchText = "···";

    // 原生 dialogue.json 口径：Locked(0)/AvailableForStart(1)/Success(4)/Fail(5) 等用数字，
    // 而 Started(2)/AvailableForFinish(3) 只写枚举名字符串；客户端对话条件按名字匹配这两个状态，
    // 写成数字 2/3 会条件不成立、入口行不渲染。这里按原生口径转换。
    private static StringOrInt QuestDialogStatus(int status) => status switch
    {
        2 => new StringOrInt("Started"),
        3 => new StringOrInt("AvailableForFinish"),
        _ => new StringOrInt(status)
    };

    /// <summary>配置里的任务状态名 → 客户端口径（Started/AvailableForFinish 用枚举名，其余用数字）</summary>
    private static StringOrInt LeafDialogStatusValue(string? status)
    {
        string s = (status ?? "").Trim();
        switch (s.ToLowerInvariant())
        {
            case "":
            case "locked":
                return new StringOrInt(0);
            case "availableforstart":
            case "available":
                return new StringOrInt(1);
            case "started":
                return new StringOrInt("Started");
            case "availableforfinish":
                return new StringOrInt("AvailableForFinish");
            case "success":
            case "completed":
                return new StringOrInt(4);
            case "fail":
            case "failed":
                return new StringOrInt(5);
        }
        if (int.TryParse(s, out int n))
        {
            return QuestDialogStatus(n);
        }
        return new StringOrInt(s);
    }

    // ==================== 入口 ====================

    /// <summary>注册 211/216/223/225/232/233/235 任务对话，并把自动跳转行注入访问对话的 state 0</summary>
    private void RegisterLeafQuestDialogues(string modFolder)
    {
        LeafDialogRootConfig? cfg = LoadLeafDialogConfig(modFolder);
        if (cfg?.Dialogs == null || cfg.Dialogs.Count == 0)
        {
            _logger.Error("[Leaf] 任务对话脚本不可用，对话任务将无法通过对话完成");
            return;
        }

        bool ok216 = TryBuildLeafQuestDialog(cfg, "q216", Quest216Id, Quest216DoneVar,
            Quest216DialogueId, Quest216SplitterId, Quest216LineFirst, Quest216LineLast, "216 疑问", null, TraderId);
        bool ok211 = TryBuildLeafQuestDialog(cfg, "q211", Quest211Id, Quest211DoneVar,
            Quest211DialogueId, Quest211SplitterId, Quest211LineFirst, Quest211LineLast, "211 沉默之人", null, TraderId);
        bool ok223 = TryBuildLeafQuestDialog(cfg, "q223", Quest223Id, Quest223DoneVar,
            Quest223DialogueId, Quest223SplitterId, Quest223LineFirst, Quest223LineLast, "223 决斗", null, TraderId);
        bool ok225 = TryBuildLeafQuestDialog(cfg, "q225", Quest225Id, Quest225DoneVar,
            Quest225DialogueId, Quest225SplitterId, Quest225LineFirst, Quest225LineLast, "225 逃离", null, TraderId);
        // q232：无线电对话，元素按原版 trader_radio 口径 IsStart=true（vanilla 6a0ef… 同款）
        _ = TryBuildLeafQuestDialog(cfg, "q232", Quest232Id, Quest232DoneVar,
            Quest232DialogueId, Quest232SplitterId, Quest232LineFirst, Quest232LineLast, "232 链接", null, LanternTraderId, isStart: true);
        // v2.3.2：q233 交付选项的 handoverQuest/handoverCond 指向隐身门控任务（f1e2/f1e3），
        // 每选项精确门控一种血清，不再使用共享交付条件（原 Q233HandoverCondId f1e0 已废弃）
        bool ok233 = TryBuildLeafQuestDialog(cfg, "q233", Quest233Id, Quest233DoneVar,
            Quest233DialogueId, Quest233SplitterId, Quest233LineFirst, Quest233LineLast, "233 逃离", null, TraderId);
        bool ok235 = TryBuildLeafQuestDialog(cfg, "q235", Quest235Id, Quest235DoneVar,
            Quest235DialogueId, Quest235SplitterId, Quest235LineFirst, Quest235LineLast, "235 海边的回响", null, TraderId);

        // Leaf 访问对话 state 0：任务对话自动入口（越靠前越先命中；按任务顺序注入）
        if (ok216)
        {
            InjectLeafVisitQuestEntry(Quest216Id, Quest216DialogueId, Quest216SplitterId);
        }
        if (ok211)
        {
            InjectLeafVisitQuestEntry(Quest211Id, Quest211DialogueId, Quest211SplitterId);
        }
        if (ok223)
        {
            InjectLeafVisitQuestEntry(Quest223Id, Quest223DialogueId, Quest223SplitterId);
        }
        if (ok225)
        {
            InjectLeafVisitQuestEntry(Quest225Id, Quest225DialogueId, Quest225SplitterId);
        }
        if (ok233)
        {
            InjectLeafVisitQuestEntry(Quest233Id, Quest233DialogueId, Quest233SplitterId);
        }
        if (ok235)
        {
            InjectLeafVisitQuestEntry(Quest235Id, Quest235DialogueId, Quest235SplitterId);
        }
        // q232：Lantern 的主对话元素（f4e0）本身就是 q232 的对话元素，不能再向自己注入
        // 「···」SwitchDialog 入口，否则 state 0 会反复跳回自身形成无限循环；打开元素即直接进入 q232 首节点。
    }

    // v2.3.2 起 q233 交付门控改走隐身门控任务（Mod.Quests.cs Q233Gate*QuestId/CondId），
    // 原 f1e0 共享交付条件已废弃（旧档案里它的 TaskConditionCounter 残留无害）

    private bool TryBuildLeafQuestDialog(LeafDialogRootConfig cfg, string key, string questId, string doneVar,
        string elementId, string splitterId, int idFirst, int idLast, string label, MongoId? handoverCondId, string npcTraderId,
        bool isStart = false, string lineIdPrefix = LeafIdPrefix, int idWidth = 3)
    {
        if (!cfg.Dialogs!.TryGetValue(key, out LeafDialogGraph? graph) || graph == null)
        {
            _logger.Error("[Leaf] quest_dialogs.json 缺少 dialogs." + key + "，该对话任务将无法进入");
            return false;
        }

        try
        {
            BuildLeafQuestDialog(key, graph, questId, doneVar, elementId, splitterId, idFirst, idLast, label, handoverCondId, npcTraderId, isStart, lineIdPrefix, idWidth);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] " + label + " 对话构建失败: " + ex.Message);
            return false;
        }
    }

    // ==================== 配置读取 ====================

    /// <summary>读 data/dialogs_config.json（Aster 同款文件名与根结构），已由 LoadLeafConfig 读过则直接复用</summary>
    private LeafDialogRootConfig? LoadLeafDialogConfig(string modFolder)
    {
        if (_dialogConfig?.Dialogs != null && _dialogConfig.Dialogs.Count > 0)
        {
            // 已由 LoadLeafConfig 读过主配置：这里补做一次拆图合并（幂等，已合并的键会被同内容覆盖）
            MergeLeafDialogFiles(_dialogConfig, modFolder);
            return _dialogConfig;
        }

        string path = IoPath.Combine(modFolder, "data", "dialogs_config.json");
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                LeafDialogRootConfig? fromFile = JsonSerializer.Deserialize<LeafDialogRootConfig>(json, LeafDialogJsonOptions);
                if (fromFile?.Dialogs != null && fromFile.Dialogs.Count > 0)
                {
                    MergeLeafDialogFiles(fromFile, modFolder);
                    _dialogConfig = fromFile;
                    return fromFile;
                }
                _logger.Error("[Leaf] dialogs_config.json 为空或缺少 dialogs，改用内置任务对话");
            }
            else
            {
                _logger.Warning("[Leaf] dialogs_config.json 不存在，改用内置任务对话（211/216 仍可运行）");
            }
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] dialogs_config.json 读取/解析失败: " + ex.Message + "（改用内置任务对话）");
        }

        try
        {
            return JsonSerializer.Deserialize<LeafDialogRootConfig>(DefaultQuestDialogsJson, LeafDialogJsonOptions);
        }
        catch (Exception ex)
        {
            _logger.Error("[Leaf] 内置任务对话解析失败（mod 自身问题）: " + ex.Message);
            return null;
        }
    }

    private static readonly JsonSerializerOptions LeafDialogJsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// v2.5.0：把 data/dialogs/&lt;key&gt;.json 合并进对话配置（每个文件就是一张图：start + nodes）。
    /// 拆文件是为了让后期长对话（q240/q246/q248）单独维护，改一张图不用碰主配置。
    /// </summary>
    private void MergeLeafDialogFiles(LeafDialogRootConfig cfg, string modFolder)
    {
        string dir = IoPath.Combine(modFolder, "data", "dialogs");
        if (!Directory.Exists(dir))
        {
            return;
        }
        List<string> files = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).ToList();
        foreach (string file in files)
        {
            string key = IoPath.GetFileNameWithoutExtension(file);
            try
            {
                LeafDialogGraph? graph = JsonSerializer.Deserialize<LeafDialogGraph>(File.ReadAllText(file), LeafDialogJsonOptions);
                if (graph?.Nodes == null || graph.Nodes.Count == 0)
                {
                    _logger.Warning("[Leaf] 对话文件为空，已跳过: " + key);
                    continue;
                }
                cfg.Dialogs![key] = graph;
                Detail("[Leaf] 对话文件已合并: " + key + " (" + graph.Nodes.Count + " 节点)");
            }
            catch (Exception ex)
            {
                _logger.Error("[Leaf] 对话文件解析失败: " + key + " -> " + ex.Message);
            }
        }
    }

    // ==================== 节点图编译器（照 Aster BuildDialogFromGraph）====================

    private void BuildLeafQuestDialog(string dialogKey, LeafDialogGraph graph, string questId, string doneVar,
        string elementId, string splitterId, int idFirst, int idLast, string label, MongoId? handoverCondId, string npcTraderId,
        bool isStart = false, string lineIdPrefix = LeafIdPrefix, int idWidth = 3)
    {
        Dictionary<string, LeafDialogNode> nodes = graph.Nodes ?? throw new Exception(label + " 对话图缺少 nodes");
        string start = graph.Start ?? throw new Exception(label + " 对话图缺少 start");

        // ---- 硬校验 ----
        List<string> errors = new List<string>();
        foreach (KeyValuePair<string, LeafDialogNode> kv in nodes)
        {
            string id = kv.Key;
            LeafDialogNode? n = kv.Value;
            if (n == null)
            {
                errors.Add("节点 \"" + id + "\" 为空");
                continue;
            }

            int kinds = (n.A != null ? 1 : 0) + ((n.P != null && !n.Quit) ? 1 : 0) + (n.Options != null ? 1 : 0) + (n.Quit ? 1 : 0);
            if (kinds != 1)
            {
                errors.Add("节点 \"" + id + "\" 必须有且只有 a / p / options / quit 之一");
                continue;
            }

            if (n.Options != null)
            {
                if (n.Options.Count == 0)
                {
                    errors.Add("节点 \"" + id + "\" 的 options 为空");
                }
                for (int oi = 0; oi < n.Options.Count; oi++)
                {
                    LeafDialogOption? o = n.Options[oi];
                    if (o == null)
                    {
                        errors.Add("节点 \"" + id + "\" 第 " + (oi + 1) + " 个选项为空");
                        continue;
                    }
                    if (o.P == null)
                    {
                        errors.Add("节点 \"" + id + "\" 第 " + (oi + 1) + " 个选项缺少 p");
                    }
                    // v2.3.4：交付门控有两种合法形态——对话级共享条件（handoverCondId，已废弃留兼容）
                    // 或每选项自带 handoverQuest/handoverCond（q233 血清按物品精确门控）。
                    // 两者都没有才算错；此前只认对话级条件，导致 q233 构建失败、f4e8 未注册（客户端 404）。
                    if (o.Handover && handoverCondId == null
                        && string.IsNullOrEmpty(o.HandoverQuest) && string.IsNullOrEmpty(o.HandoverCond))
                    {
                        errors.Add("节点 \"" + id + "\" 第 " + (oi + 1) + " 个选项使用了 handover，但既没有 handoverQuest/handoverCond 也没有对话级交付条件");
                    }
                    if (!o.Quit && (o.Next == null || !nodes.ContainsKey(o.Next)))
                    {
                        errors.Add("节点 \"" + id + "\" 第 " + (oi + 1) + " 个选项跳转到不存在的节点 \"" + o.Next + "\"");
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

            if (n.Options != null && n.Complete)
            {
                errors.Add("节点 \"" + id + "\" 不能在 options 上使用 complete");
            }
        }
        if (!nodes.ContainsKey(start))
        {
            errors.Add("start 节点 \"" + start + "\" 不存在");
        }
        if (errors.Count > 0)
        {
            throw new Exception("对话图校验失败: " + string.Join("; ", errors));
        }

        // ---- 可达性 + 离开路径 ----
        HashSet<string> reachable = new HashSet<string>();
        Stack<string> stack = new Stack<string>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            string id = stack.Pop();
            if (!reachable.Add(id) || !nodes.TryGetValue(id, out LeafDialogNode? rn) || rn == null)
            {
                continue;
            }
            if (rn.Options != null)
            {
                foreach (LeafDialogOption o in rn.Options)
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
            if (!reachable.Contains(id))
            {
                _logger.Warning("[Leaf] " + label + " 对话节点 \"" + id + "\" 从 start 不可达（孤立节点）");
            }
        }
        bool hasQuit = reachable.Any(id => nodes.TryGetValue(id, out LeafDialogNode? qn) && qn != null && qn.Quit);
        if (!hasQuit)
        {
            throw new Exception("从 start 出发没有任何路径能到达离开(quit)节点");
        }

        // ---- 状态号分配：BFS，一个节点一个状态号 ----
        Dictionary<string, int> stateOf = new Dictionary<string, int>();
        Queue<string> bfs = new Queue<string>();
        stateOf[start] = 0;
        bfs.Enqueue(start);
        while (bfs.Count > 0)
        {
            LeafDialogNode n = nodes[bfs.Dequeue()];
            List<string> targets = new List<string>();
            if (n.Options != null)
            {
                foreach (LeafDialogOption o in n.Options)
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
        var dialogOrigins = new Dictionary<MongoId, string>();
        var dialogInlineTexts = new Dictionary<MongoId, Dictionary<string, string>?>();
        int nextId = idFirst;
        string Nid()
        {
            if (nextId > idLast)
            {
                throw new Exception(label + " 对话 id 段（" + lineIdPrefix + idFirst.ToString("x") + "~" + idLast.ToString("x") + "）用尽，请删减节点");
            }
            return lineIdPrefix + (nextId++).ToString("x" + idWidth);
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
            TraderDialogAnimationData ad = LeafAnim(sid, text);
            ad.Subtitles[0].End = LineDur(text);
            return ad;
        }

        TraderDialogTrigger VarTrigger(int state, string? gatedQuestId = null, params int[] statuses)
        {
            var conds = new List<TraderDialogCondition>
            {
                new TraderDialogVariableValueCondition
                {
                    Type = "VariableValue", VariableId = new MongoId(elementId),
                    Value = state, Operator = "=="
                }
            };
            if (gatedQuestId != null)
            {
                conds.Add(new TraderDialogQuestStatusCondition
                {
                    Type = "QuestStatus", QuestId = new MongoId(gatedQuestId),
                    Status = statuses.Select(QuestDialogStatus).ToList()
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

        TraderDialogAction SetVar(string varId, int val, string scope) => new TraderDialogAction
        {
            Id = new MongoId(Nid()), Type = "SetVariable",
            VariableId = new MongoId(varId), Value = new StringOrInt(val), SaveScope = scope
        };

        TraderDialogAction AcceptQ(string qid) => new TraderDialogAction
        {
            Id = new MongoId(Nid()), Type = "AcceptQuest", QuestId = new MongoId(qid), NeedNotification = true
        };

        TraderDialogAction Handover(string qid, MongoId condId) => new TraderDialogAction
        {
            Id = new MongoId(Nid()),
            Type = "HandoverItem",
            QuestId = new MongoId(qid),
            ConditionId = condId,
            NeedNotification = true,
            PartialHandover = false
        };

        TraderDialogAction Quit() => new TraderDialogAction
        {
            Id = new MongoId(Nid()), Type = "QuitAction", NeedNotification = false
        };

        // v2.5.0：节点级打点（key=Profile 变量 id，value=数值）
        void AddNodeVars(Dictionary<string, double>? vars, List<TraderDialogAction> acts)
        {
            if (vars == null)
            {
                return;
            }
            foreach (KeyValuePair<string, double> kv in vars)
            {
                acts.Add(SetVar(kv.Key, (int)Math.Round(kv.Value), "Profile"));
            }
        }

        void NpcLine(string text, string? origin, Dictionary<string, string>? inlineTexts, TraderDialogTrigger trigger, params TraderDialogAction[] acts)
        {
            string lid = Nid(), sid = Nid();
            lines.Add(new TraderDialogLine
            {
                Id = new MongoId(lid),
                DialogSide = "Npc",
                IconType = "DialogBubble",
                ConfirmationKey = null,
                AnimationData = AnimFor(sid, text),
                Actions = acts.ToList(),
                Trigger = trigger,
                TraderId = new MongoId(npcTraderId)
            });
            MongoId sidId = new MongoId(sid);
            loc[sidId] = text;
            if (!string.IsNullOrEmpty(origin)) dialogOrigins[sidId] = origin!;
            dialogInlineTexts[sidId] = inlineTexts;
        }

        void PlayerLine(string text, int state, string icon, string? origin, Dictionary<string, string>? inlineTexts, TraderDialogTrigger trigger, params TraderDialogAction[] acts)
        {
            string lid = Nid(), sid = Nid();
            lines.Add(new TraderDialogLine
            {
                Id = new MongoId(lid),
                DialogSide = "Player",
                IconType = icon,
                ConfirmationKey = null,
                AnimationData = AnimFor(sid, text),
                Actions = acts.ToList(),
                Trigger = trigger,
                TraderId = null
            });
            MongoId sidId = new MongoId(sid);
            loc[sidId] = text;
            if (!string.IsNullOrEmpty(origin)) dialogOrigins[sidId] = origin!;
            dialogInlineTexts[sidId] = inlineTexts;
        }

        List<string> stateLog = new List<string>();
        foreach (KeyValuePair<string, int> pair in stateOf.OrderBy(p => p.Value).ToList())
        {
            string id = pair.Key;
            int state = pair.Value;
            LeafDialogNode n = nodes[id];

            if (n.Quit)
            {
                PlayerLine(n.P ?? "离开", state, "QuitIcon", "nodes." + id + ".P", n.Texts, VarTrigger(state), Quit());
                stateLog.Add(state + ":quit");
                continue;
            }

            if (n.Options != null)
            {
                for (int oi = 0; oi < n.Options.Count; oi++)
                {
                    LeafDialogOption o = n.Options[oi];
                    if (o == null)
                    {
                        continue;
                    }
                    string optOrigin = "options." + id + "." + oi;
                    if (o.Quit)
                    {
                        PlayerLine(o.P ?? "离开", state, "QuitIcon", optOrigin, o.Texts, VarTrigger(state), Quit());
                        continue;
                    }

                    var optActs = new List<TraderDialogAction>();
                    TraderDialogTrigger optTrig = VarTrigger(state);
                    // v2.5.0：选项可见性——按任务状态 / 按 Profile 变量实时评估（不满足时客户端不渲染该选项）
                    if (!string.IsNullOrEmpty(o.NeedQuest))
                    {
                        List<StringOrInt> statuses = (o.NeedQuestStatus ?? new List<string>())
                            .Select(LeafDialogStatusValue).ToList();
                        if (statuses.Count == 0)
                        {
                            statuses = new List<StringOrInt>
                            {
                                new StringOrInt(1), new StringOrInt(2), new StringOrInt(3),
                                new StringOrInt("Started"), new StringOrInt("AvailableForFinish")
                            };
                        }
                        optTrig.Conditions[0].Conditions.Add(new TraderDialogQuestStatusCondition
                        {
                            Type = "QuestStatus",
                            QuestId = new MongoId(o.NeedQuest),
                            Status = statuses
                        });
                    }
                    if (!string.IsNullOrEmpty(o.NeedVar))
                    {
                        optTrig.Conditions[0].Conditions.Add(new TraderDialogVariableValueCondition
                        {
                            Type = "VariableValue",
                            VariableId = new MongoId(o.NeedVar),
                            Value = (int)Math.Round(o.NeedVarValue ?? 1.0),
                            Operator = string.IsNullOrEmpty(o.NeedVarOp) ? "==" : o.NeedVarOp!
                        });
                    }
                    if (o.Handover)
                    {
                        // 交付选项：动作 = HandoverItem（按引用条件的任务收物品）+ 置完成变量 + 推进对话状态。
                        // v2.7.0：q233 用 needVar 按持仓实时控制选项可见性（客户端 HasItemForHandover 在 Leaf
                        // 自定义对话里不能可靠按库存过滤）；带 needVar 时不再追加 HasItemForHandover 条件，
                        // handoverQuest/handoverCond 仅保留给 HandoverItem 动作扣物。未带 needVar 的沿用原逻辑。
                        MongoId gateQuestId;
                        MongoId gateCondId;
                        if (!string.IsNullOrEmpty(o.HandoverQuest) && !string.IsNullOrEmpty(o.HandoverCond))
                        {
                            gateQuestId = new MongoId(o.HandoverQuest);
                            gateCondId = new MongoId(o.HandoverCond);
                        }
                        else if (handoverCondId != null)
                        {
                            // 兼容旧口径：未携带 per-option 引用时退回共享条件（当前无任务使用）
                            gateQuestId = new MongoId(questId);
                            gateCondId = handoverCondId.Value;
                        }
                        else
                        {
                            throw new Exception(label + " 节点 \"" + id + "\" 的交付选项缺少 handoverQuest/handoverCond");
                        }
                        if (string.IsNullOrEmpty(o.NeedVar))
                        {
                            optTrig.Conditions[0].Conditions.Add(new TraderDialogHasItemForHandoverCondition
                            {
                                Type = "HasItemForHandover",
                                QuestId = gateQuestId,
                                ConditionId = gateCondId,
                                Partial = false
                            });
                        }
                        optActs.Add(Handover((string)gateQuestId, gateCondId));
                        optActs.Add(SetVar(doneVar, 1, "Profile"));
                        optActs.Add(SetVar(elementId, stateOf[o.Next!], "Dialogue"));
                    }
                    else
                    {
                        optActs.Add(SetVar(elementId, stateOf[o.Next!], "Dialogue"));
                    }
                    // v2.5.0：选项打点（剧情分支 flag，存 Profile 域，任务 AFS 的 GlobalVariableValue 读取）
                    if (o.SetVars != null)
                    {
                        foreach (KeyValuePair<string, double> sv in o.SetVars)
                        {
                            optActs.Add(SetVar(sv.Key, (int)Math.Round(sv.Value), "Profile"));
                        }
                    }
                    PlayerLine(o.P!, state, "DialogBubble", optOrigin, o.Texts, optTrig, optActs.ToArray());
                }
                stateLog.Add(state + ":options(" + n.Options.Count + ")");
                continue;
            }

            string text = n.A ?? n.P ?? "";
            if (n.Complete)
            {
                // 双变体：任务未接取(0/1) → 接取 + 置完成变量；已接取/已完成(2/3) → 仅置完成变量
                void EmitCompleteLine(TraderDialogTrigger trigger, bool accept)
                {
                    var acts = new List<TraderDialogAction>();
                    if (accept)
                    {
                        acts.Add(AcceptQ(questId));
                    }
                    acts.Add(SetVar(doneVar, 1, "Profile"));
                    acts.Add(SetVar(elementId, stateOf[n.Next!], "Dialogue"));
                    AddNodeVars(n.SetVars, acts);
                    if (n.A != null)
                    {
                        NpcLine(text, "nodes." + id + ".A", n.Texts, trigger, acts.ToArray());
                    }
                    else
                    {
                        PlayerLine(text, state, "DialogBubble", "nodes." + id + ".P", n.Texts, trigger, acts.ToArray());
                    }
                }

                EmitCompleteLine(VarTrigger(state, questId, 0, 1), true);
                EmitCompleteLine(VarTrigger(state, questId, 2, 3), false);
                stateLog.Add(state + ":complete");
                continue;
            }

            if (n.Accept)
            {
                // 接取行（对话首行）：任务未接取(0/1) → 接取 + 推进；已接取/已完成(2/3) → 仅推进
                void EmitAcceptLine(TraderDialogTrigger trigger, bool accept)
                {
                    var acts = new List<TraderDialogAction>();
                    if (accept)
                    {
                        acts.Add(AcceptQ(questId));
                    }
                    acts.Add(SetVar(elementId, stateOf[n.Next!], "Dialogue"));
                    AddNodeVars(n.SetVars, acts);
                    if (n.A != null)
                    {
                        NpcLine(text, "nodes." + id + ".A", n.Texts, trigger, acts.ToArray());
                    }
                    else
                    {
                        PlayerLine(text, state, "DialogBubble", "nodes." + id + ".P", n.Texts, trigger, acts.ToArray());
                    }
                }

                EmitAcceptLine(VarTrigger(state, questId, 0, 1), true);
                EmitAcceptLine(VarTrigger(state, questId, 2, 3), false);
                stateLog.Add(state + ":accept");
                continue;
            }

            TraderDialogTrigger trig = VarTrigger(state);
            var plainActs = new List<TraderDialogAction> { SetVar(elementId, stateOf[n.Next!], "Dialogue") };
            AddNodeVars(n.SetVars, plainActs);
            if (n.A != null)
            {
                NpcLine(text, "nodes." + id + ".A", n.Texts, trig, plainActs.ToArray());
                stateLog.Add(state + ":a");
            }
            else
            {
                PlayerLine(text, state, "DialogBubble", "nodes." + id + ".P", n.Texts, trig, plainActs.ToArray());
                stateLog.Add(state + ":p");
            }
        }

        TraderDialogElement element = new TraderDialogElement
        {
            Id = new MongoId(elementId),
            // 原版 trader_radio 的对话元素（6a0ef…）IsStart=true；q232 走无线电，对齐该口径，其余仍是 false
            IsStart = isStart,
            MainVariable = new MongoId(elementId),
            MainTrader = new MongoId(npcTraderId),
            SubTraders = new List<MongoId>(),
            StartPoints = new Dictionary<MongoId, int>
            {
                [new MongoId(splitterId)] = 0
            },
            Lines = lines,
            LocalizationDictionary = new Dictionary<string, Dictionary<MongoId, string>>()
        };

        // 12.27 本地化接口：dialogs.<dialogKey>（locales/<lang>.json）→ 节点/选项内联 texts → misc.leave → 中文原文
        foreach (string lang in DialogueLangs)
        {
            var langLoc = new Dictionary<MongoId, string>(loc.Count);
            foreach (KeyValuePair<MongoId, string> kv in loc)
            {
                dialogOrigins.TryGetValue(kv.Key, out string? origin);
                dialogInlineTexts.TryGetValue(kv.Key, out Dictionary<string, string>? inline);
                langLoc[kv.Key] = ResolveLeafDialogText(lang, dialogKey, origin, kv.Value, inline);
            }
            element.LocalizationDictionary[lang] = langLoc;
        }

        LeafTraderLoad.RegisterDialogPlaceholders(element);
        _templateTable.Dialogue.Elements.Add(element);
        DialogueRegistered("[Leaf] " + label + " 对话已注册: " + elementId
            + " (节点=" + nodes.Count + ", 行=" + lines.Count + ", id=f" + idFirst.ToString("x") + "~f" + (nextId - 1).ToString("x") + ")");
        Detail("[Leaf] " + label + " 对话状态表: " + string.Join(" ", stateLog));
    }

    // ==================== 访问对话 state 0 自动跳转 ====================

    /// <summary>
    /// 向指定商人的访问对话元素追加一条 Npc「···」行：主变量==0 且任务状态为可接/已接时，
    /// 点击即 SwitchDialog 进入该任务对话（Aster 的 q28 自动入口同款机制）。
    /// hostTraderId 为空时注入 Leaf 自己的访问对话。
    /// </summary>
    private void InjectLeafVisitQuestEntry(string questId, string dialogId, string splitterId, string? hostTraderId = null,
        Dictionary<string, int>? needVars = null)
    {
        TraderDialogElement? visit;
        MongoId stateVarId;
        if (hostTraderId == null)
        {
            visit = _templateTable.Dialogue.Elements
                .FirstOrDefault(e => (string)e.Id == MainDialogueId);
            stateVarId = new MongoId(MainDialogueId);
        }
        else
        {
            MongoId hostId = new MongoId(hostTraderId);
            if (!_tradersTable.TryGetValue(hostId, out Trader? host) || host?.Base?.MainDialogue == null)
            {
                _logger.Warning("[Leaf] 无法注入 " + hostTraderId + " 访问入口：商人不存在（未实装？）: " + questId);
                return;
            }
            string hostElementId = (string)host.Base.MainDialogue;
            visit = _templateTable.Dialogue.Elements.FirstOrDefault(e => (string)e.Id == hostElementId);
            // 主变量以元素实际 MainVariable 为准（原版元素与 Leaf 元素同约定：MainVariable=元素id）
            stateVarId = visit?.MainVariable ?? new MongoId(hostElementId);
        }
        if (visit == null)
        {
            _logger.Warning("[Leaf] 访问对话元素不存在，无法注入自动跳转入口: " + questId);
            return;
        }
        if ((string)visit.Id == dialogId)
        {
            Detail("[Leaf] 跳过对话自注入[" + (hostTraderId ?? TraderId) + "]: 任务 " + questId + " 的对话元素 " + dialogId + " 即宿主主对话，打开即从 state 0 开始");
            return;
        }

        // Aster 同款：自动入口只挂 state 0（开场），进去就 SwitchDialog 强制跳转
        int idStart = _leafVisitSwitchIdNext;
        if (idStart + 2 > 0x0F7)
        {
            _logger.Warning("[Leaf] 自动跳转入口 id 段已用尽（0a0~0f7）");
            return;
        }
        _leafVisitSwitchIdNext = idStart + 3;

        string lid = VisitIdPrefix + idStart.ToString("x3");
        string sid = VisitIdPrefix + (idStart + 1).ToString("x3");
        string aid = VisitIdPrefix + (idStart + 2).ToString("x3");
        string hostLabel = hostTraderId == null ? "Leaf" : hostTraderId;

        // Aster 同款：自动入口行必须排在闲聊行之前——state 0 同时匹配入口行与开场闲聊行时，
        // 排在前面的 Npc 入口行先被自动命中执行 SwitchDialog；追加到末尾会被开场闲聊行抢先推进状态而永远匹配不到。
        // v2.6.0：入口附加 Profile 变量门控（q244 的两张分支图按 FlagOath 1/2 分流）
        var entryConds = new List<TraderDialogCondition>
        {
            new TraderDialogVariableValueCondition
            {
                Type = "VariableValue",
                VariableId = stateVarId,
                Value = 0,
                Operator = "=="
            },
            new TraderDialogQuestStatusCondition
            {
                Type = "QuestStatus",
                QuestId = new MongoId(questId),
                // 数字与枚举名字符串双写兜底：AvailableForStart(1)/Started(2)/AvailableForFinish(3)
                // 原生 dialogue.json 两种写法都存在，Aster 用数字，避免客户端只认其中一种编码时条件落空。
                Status = new List<StringOrInt>
                {
                    new StringOrInt(1),
                    new StringOrInt(2),
                    new StringOrInt(3),
                    new StringOrInt("Started"),
                    new StringOrInt("AvailableForFinish")
                }
            }
        };
        if (needVars != null)
        {
            foreach (KeyValuePair<string, int> nv in needVars)
            {
                entryConds.Add(new TraderDialogVariableValueCondition
                {
                    Type = "VariableValue",
                    VariableId = new MongoId(nv.Key),
                    Value = nv.Value,
                    Operator = "=="
                });
            }
        }

        var entryLine = new TraderDialogLine
        {
            Id = new MongoId(lid),
            DialogSide = "Npc",
            IconType = "DialogBubble",
            ConfirmationKey = null,
            AnimationData = LeafAnim(sid, VisitSwitchText),
            Actions = new List<TraderDialogAction>
            {
                new TraderDialogAction
                {
                    Id = new MongoId(aid),
                    Type = "SwitchDialog",
                    DialogId = new MongoId(dialogId),
                    SplitterNodeId = new MongoId(splitterId),
                    NeedNotification = false
                }
            },
            Trigger = new TraderDialogTrigger
            {
                Type = "MainLogicalGroup",
                Conditions = new List<TraderDialogConditionGroup>
                {
                    new TraderDialogConditionGroup
                    {
                        Type = "LogicalSubGroup",
                        Conditions = entryConds
                    }
                }
            },
            TraderId = new MongoId(TraderId)
        };
        visit.Lines.Insert(0, entryLine);

        foreach (string lang in DialogueLangs)
        {
            if (!visit.LocalizationDictionary.TryGetValue(lang, out Dictionary<MongoId, string>? dict) || dict == null)
            {
                dict = new Dictionary<MongoId, string>();
                visit.LocalizationDictionary[lang] = dict;
            }
            dict[new MongoId(sid)] = VisitSwitchText;
        }

        Detail("[Leaf] 访问对话自动入口已注入[" + hostLabel + "]: 任务 " + questId + " -> 对话 " + dialogId + " (id=" + lid + "~" + aid + ")");
    }

    // ==================== 配置模型 ====================

    public sealed class LeafDialogRootConfig
    {
        public Dictionary<string, LeafDialogGraph>? Dialogs { get; set; }
    }

    public sealed class LeafDialogGraph
    {
        public string? Start { get; set; }
        public Dictionary<string, LeafDialogNode>? Nodes { get; set; }
    }

    public sealed class LeafDialogNode
    {
        public string? A { get; set; }
        public string? P { get; set; }
        public string? Next { get; set; }
        public List<LeafDialogOption>? Options { get; set; }
        public bool Quit { get; set; }
        public bool Complete { get; set; }
        /// <summary>节点文本行触发时置位的 Profile 变量（key=变量 id，value=数值）；用于剧情分支打点</summary>
        public Dictionary<string, double>? SetVars { get; set; }
        /// <summary>接取行：这句台词触发时按任务状态双变体发射（未接取→AcceptQuest+推进；已接取→仅推进）</summary>
        public bool Accept { get; set; }
        /// <summary>可选：按语言覆盖本节点文本，如 { "en": "Leave" }；没写的语言用 a/p 原文</summary>
        public Dictionary<string, string>? Texts { get; set; }
    }

    public sealed class LeafDialogOption
    {
        public string? P { get; set; }
        public string? Next { get; set; }
        public bool Quit { get; set; }
        /// <summary>交付选项：门控 HasItemForHandover + HandoverItem 动作 + 置完成变量（q233 交付血清用）；
        /// v2.3.2 起每选项必须携带自己的门控引用（handoverQuest/handoverCond），不再共用单一条件</summary>
        public bool Handover { get; set; }
        /// <summary>交付门控任务 id（隐身门控任务的 MongoId；该任务 AFF 里有对应的单目标交付条件）</summary>
        public string? HandoverQuest { get; set; }
        /// <summary>交付门控条件 id（HandoverQuest 任务 AFF 里的 HandoverItem 条件 id）</summary>
        public string? HandoverCond { get; set; }
        /// <summary>可见性：任务处于指定状态之一才显示（配合 needQuestStatus；为空=任意状态）</summary>
        public string? NeedQuest { get; set; }
        public List<string>? NeedQuestStatus { get; set; }
        /// <summary>可见性：变量值比较（needVar/needVarValue/needVarOp，默认 ==）；不满足则整个选项不渲染</summary>
        public string? NeedVar { get; set; }
        public double? NeedVarValue { get; set; }
        public string? NeedVarOp { get; set; }
        /// <summary>可见性：持有某物品才显示（客户端无纯库存条件，当前不使用；物品相关分支一律用 needVar 打点）</summary>
        /// <summary>选中后置位的 Profile 变量（key=变量 id，value=数值）</summary>
        public Dictionary<string, double>? SetVars { get; set; }
        /// <summary>可选：按语言覆盖选项文本，如 { "en": "Leave" }</summary>
        public Dictionary<string, string>? Texts { get; set; }
    }

    // ==================== 内置默认对话（与交付包 data/quest_dialogs.json 完全一致）====================

    private const string DefaultQuestDialogsJson = """
  {
    "_说明": "Leaf 对话任务节点图。每个节点必须有且只有 a（Leaf 台词）/ p（玩家台词）/ options（选项组）/ quit（离开）之一；a/p 用 next 指向下一节点；options 每项 p=选项文本、next=跳转节点、quit=true=离开；complete=true 表示这句台词结束时完成本任务（自动接取+置完成变量，可重复进入）。台词逐字来自 Leaf.txt，换行已按物理行拆成连续节点。改完重启服务器生效；写错时日志会指出具体节点，并自动回退到内置默认对话。",
    "dialogs": {
      "visit": {
        "start": "0",
        "nodes": {
          "0": {
            "a": "······",
            "next": "1"
          },
          "1": {
            "options": [
              {
                "p": "······",
                "next": "2"
              },
              {
                "p": "离开",
                "texts": {
                  "en": "Leave",
                  "ru": "Уйти"
                },
                "quit": true
              }
            ]
          },
          "2": {
            "a": "·······",
            "next": "3"
          },
          "3": {
            "p": "·········",
            "next": "4"
          },
          "4": {
            "a": "··········",
            "next": "5"
          },
          "5": {
            "p": "············",
            "next": "6"
          },
          "6": {
            "a": "·············",
            "next": "7"
          },
          "7": {
            "p": "···············",
            "next": "8"
          },
          "8": {
            "a": "················",
            "next": "9"
          },
          "9": {
            "p": "······那个···",
            "next": "10"
          },
          "10": {
            "a": "···笨蛋在说话。",
            "next": "1"
          }
        }
      },
      "q211": {
        "start": "0",
        "nodes": {
          "0": {
            "a": "·········",
            "next": "1"
          },
          "1": {
            "p": "······你好？",
            "next": "2"
          },
          "2": {
            "a": "······",
            "next": "3"
          },
          "3": {
            "options": [
              {
                "p": "······",
                "next": "4"
              },
              {
                "p": "你是Leaf吗？",
                "next": "4"
              }
            ]
          },
          "4": {
            "a": "······",
            "next": "5"
          },
          "5": {
            "p": "······",
            "next": "6"
          },
          "6": {
            "a": "Leaf什么都不会告诉你的。",
            "next": "7"
          },
          "7": {
            "options": [
              {
                "p": "呃····",
                "next": "8"
              },
              {
                "p": "···啊，所以你确实是Leaf？",
                "next": "8"
              }
            ]
          },
          "8": {
            "a": "······",
            "next": "9"
          },
          "9": {
            "p": "我没有恶意。只是看到了和你有关的一张字条才来这附近的。",
            "next": "10"
          },
          "10": {
            "a": "···骗子。",
            "next": "11"
          },
          "11": {
            "p": "······",
            "next": "12"
          },
          "12": {
            "a": "Leaf不相信陌生人。",
            "next": "13"
          },
          "13": {
            "p": "那怎么样Leaf才能相信我呢？",
            "next": "14"
          },
          "14": {
            "a": "怎么样都不行。",
            "next": "15"
          },
          "15": {
            "p": "······",
            "next": "16"
          },
          "16": {
            "a": "你投降吧。",
            "next": "17"
          },
          "17": {
            "a": "不然等Linna姐姐回来，你就死定了。",
            "next": "18"
          },
          "18": {
            "options": [
              {
                "p": "那我投降！",
                "next": "19"
              },
              {
                "p": "Linna姐姐是谁？这张字条上面对话的人吗？",
                "next": "19"
              }
            ]
          },
          "19": {
            "a": "······",
            "next": "20"
          },
          "20": {
            "p": "···不能给我一次机会吗？我可以帮你。",
            "next": "21"
          },
          "21": {
            "a": "不能。",
            "next": "22"
          },
          "22": {
            "p": "····那有没有什么想要我帮忙的事情？",
            "next": "23"
          },
          "23": {
            "a": "···没有。",
            "next": "24"
          },
          "24": {
            "p": "···真的吗？",
            "next": "25"
          },
          "25": {
            "a": "······",
            "next": "26"
          },
          "26": {
            "a": "Leaf不会拜托陌生人帮忙。",
            "next": "27"
          },
          "27": {
            "a": "但是······Leaf也没有办法拦着你去做你想做的事情。",
            "next": "28"
          },
          "28": {
            "p": "···那我想做什么呢？",
            "next": "29"
          },
          "29": {
            "a": "······杀人。",
            "next": "30"
          },
          "30": {
            "a": "杀很多很多人。",
            "next": "31"
          },
          "31": {
            "p": "······",
            "next": "32",
            "complete": true
          },
          "32": {
            "quit": true,
            "p": "离开"
          }
        }
      },
      "q216": {
        "start": "0",
        "nodes": {
          "0": {
            "a": "······",
            "next": "1"
          },
          "1": {
            "p": "怎么样？这下相信我了吧？",
            "next": "2"
          },
          "2": {
            "a": "······",
            "next": "3"
          },
          "3": {
            "a": "···更可疑了。",
            "next": "4"
          },
          "4": {
            "p": "······我只想问几个问题。",
            "next": "5"
          },
          "5": {
            "a": "······",
            "next": "6"
          },
          "6": {
            "a": "Leaf只会回答你和Leaf有关的问题。",
            "next": "7"
          },
          "7": {
            "p": "那你的朋友呢？",
            "next": "8"
          },
          "8": {
            "a": "······",
            "next": "9"
          },
          "9": {
            "p": "······",
            "next": "10"
          },
          "10": {
            "a": "···Leaf答应过Linna姐姐。所以Leaf不会告诉你。",
            "next": "11"
          },
          "11": {
            "p": "······那你到底是谁？为什么会在这里？",
            "next": "12"
          },
          "12": {
            "a": "······",
            "next": "13"
          },
          "13": {
            "a": "Leaf是······",
            "next": "14"
          },
          "14": {
            "a": "是Leaf。在这里是因为生病了。",
            "next": "15"
          },
          "15": {
            "p": "现在还没有好转吗？",
            "next": "16"
          },
          "16": {
            "a": "嗯。",
            "next": "17"
          },
          "17": {
            "p": "有什么我能做的吗？",
            "next": "18"
          },
          "18": {
            "a": "······",
            "next": "19"
          },
          "19": {
            "a": "没有。",
            "next": "20"
          },
          "20": {
            "p": "真的吗？",
            "next": "21"
          },
          "21": {
            "a": "······没有。",
            "next": "22"
          },
          "22": {
            "p": "那你要不要看看这张字条？我在外面发现的，应该是你朋友留下的东西。",
            "next": "23"
          },
          "23": {
            "a": "······嗯。",
            "next": "24"
          },
          "24": {
            "p": "（交给Leaf字条）",
            "next": "25"
          },
          "25": {
            "a": "······",
            "next": "26"
          },
          "26": {
            "p": "······怎么了？",
            "next": "27"
          },
          "27": {
            "a": "······",
            "next": "28"
          },
          "28": {
            "a": "···Leaf还想要更多这种字条。",
            "next": "29"
          },
          "29": {
            "p": "更多？你的朋友会写更多这些东西吗？",
            "next": "30"
          },
          "30": {
            "a": "······",
            "next": "31"
          },
          "31": {
            "p": "···那有什么提示可以给我吗？要专门找这种东西可能有点困难·····",
            "next": "32"
          },
          "32": {
            "a": "···没有。",
            "next": "33"
          },
          "33": {
            "a": "Leaf不需要你专门找。",
            "next": "34"
          },
          "34": {
            "a": "Leaf······会给你很多很多钱。只要你多留意一下。",
            "next": "35"
          },
          "35": {
            "p": "···你哪来的很多很多钱？",
            "next": "36"
          },
          "36": {
            "a": "Leaf知道这家实验室的金库密码。",
            "next": "37"
          },
          "37": {
            "p": "·······？",
            "next": "38"
          },
          "38": {
            "a": "Leaf已经把钱全都拿走了。",
            "next": "39a"
          },
          "39a": {
            "p": "···你拿这么多钱做什么······",
            "next": "39b"
          },
          "39b": {
            "a": "······",
            "next": "39c"
          },
          "39c": {
            "a": "总有一天，Leaf会和Leaf的家人一起离开这里。在外面生活会需要这些。",
            "next": "39d"
          },
          "39d": {
            "a": "而且···Leaf不像Linna姐姐那么厉害，所以只能用这种方式帮助她们。",
            "next": "39"
          },
          "39": {
            "p": "···那为什么你会知道什么金库密码？",
            "next": "40"
          },
          "40": {
            "a": "······",
            "next": "41"
          },
          "41": {
            "a": "之前，Leaf在这座实验室生活过。Leaf的实验员会当着Leaf的面输密码。",
            "next": "42"
          },
          "42": {
            "p": "·····你的实验员？",
            "next": "43"
          },
          "43": {
            "a": "嗯。",
            "next": "44"
          },
          "44": {
            "p": "那你是·····",
            "next": "45"
          },
          "45": {
            "a": "实验体。",
            "next": "46"
          },
          "46": {
            "p": "······",
            "next": "47",
            "complete": true
          },
          "47": {
            "quit": true,
            "p": "离开"
          }
        }
      },
      "q223": {
        "start": "0",
        "nodes": {
          "0": {
            "a": "······",
            "next": "1",
            "accept": true
          },
          "1": {
            "p": "我又找到你要的字条了······",
            "next": "2"
          },
          "2": {
            "a": "好。",
            "next": "3"
          },
          "3": {
            "p": "······你在干什么？",
            "next": "4"
          },
          "4": {
            "a": "Leaf在练习。",
            "next": "5"
          },
          "5": {
            "p": "···练习？",
            "next": "6"
          },
          "6": {
            "a": "中国功夫。",
            "next": "6_2"
          },
          "6_2": {
            "a": "很厉害，Lantern姐姐教我的。",
            "next": "7"
          },
          "7": {
            "p": "呃·····",
            "next": "7a"
          },
          "10": {
            "a": "······等Leaf练习到可以一拳把别人打翻的时候，士兵先生就不会这样想了。",
            "next": "11"
          },
          "11": {
            "options": [
              {
                "p": "跑过去的时候被别人一枪做掉了怎么办？",
                "next": "14"
              },
              {
                "p": "我看好你。",
                "next": "12"
              }
            ]
          },
          "12": {
            "a": "那士兵先生要一起练吗？",
            "next": "13"
          },
          "13": {
            "p": "我就算了·····",
            "next": "14"
          },
          "14": {
            "a": "······",
            "next": "14a"
          },
          "15": {
            "p": "······（交给Leaf字条。）",
            "next": "16"
          },
          "16": {
            "a": "······",
            "next": "17"
          },
          "17": {
            "p": "她们是把你留在这里了？",
            "next": "18"
          },
          "18": {
            "a": "···士兵先生下次不准看字条里的内容了。",
            "next": "19"
          },
          "19": {
            "options": [
              {
                "p": "好好好······",
                "next": "20"
              },
              {
                "p": "就看就看。",
                "next": "20"
              }
            ]
          },
          "20": {
            "a": "······",
            "next": "20_2"
          },
          "20_2": {
            "a": "Linna姐姐有必须要前进的理由，就像士兵先生想要离开这座城市一样。",
            "next": "21"
          },
          "21": {
            "options": [
              {
                "p": "我觉的不管是什么都不应该成为她们抛下你的理由。如果Leaf是我的家人，为了你，我可以选择不离开这座城市。",
                "next": "22"
              },
              {
                "p": "嗯，我能理解。",
                "next": "27"
              }
            ]
          },
          "22": {
            "a": "···不要。",
            "next": "23"
          },
          "23": {
            "p": "······为什么？",
            "next": "24"
          },
          "24": {
            "a": "如果是那样的话，士兵先生就要进入Leaf的暗杀名单了。",
            "next": "25"
          },
          "25": {
            "p": "···那个板子上的？",
            "next": "26"
          },
          "26": {
            "a": "嗯。",
            "next": "26_2"
          },
          "26_2": {
            "a": "不想离开这里的士兵先生······迟早会被这里腐化的。",
            "next": "26_3"
          },
          "26_3": {
            "a": "如果真的有那一天，不管士兵先生在什么地方，Leaf都会追杀你到天涯海角。",
            "next": "28"
          },
          "27": {
            "a": "那就好。",
            "next": "27_2"
          },
          "27_2": {
            "a": "士兵先生该继续出发了，Leaf还要锻炼。",
            "next": "28"
          },
          "28": {
            "p": "······",
            "next": "29",
            "complete": true
          },
          "29": {
            "quit": true,
            "p": "离开"
          },
          "7a": {
            "a": "···士兵先生没听过吗？",
            "next": "7b"
          },
          "7b": {
            "p": "我只记的中国有句古话叫······那个···七步之外是枪快。",
            "next": "7c"
          },
          "7c": {
            "a": "只要Leaf跑的够快就可以打赢了，Lantern和Linna姐姐都能做到。",
            "next": "7d"
          },
          "7d": {
            "p": "······七步之内枪又快又准。",
            "next": "10"
          },
          "14a": {
            "a": "那leaf要看字条。",
            "next": "15"
          }
        }
      },
      "q225": {
        "start": "0",
        "nodes": {
          "0": {
            "a": "···士兵先生。",
            "next": "1",
            "accept": true
          },
          "1": {
            "p": "嗯？",
            "next": "2"
          },
          "2": {
            "a": "Leaf想要离开这里。",
            "next": "3"
          },
          "3": {
            "p": "······离开这里？你是说····？",
            "next": "4"
          },
          "4": {
            "a": "这间实验室。",
            "next": "4_2"
          },
          "4_2": {
            "a": "Leaf不想再继续呆在这里了。",
            "next": "5"
          },
          "5": {
            "p": "···你的病好了吗？",
            "next": "6"
          },
          "6": {
            "a": "Leaf没有生病。",
            "next": "6_2"
          },
          "6_2": {
            "a": "Leaf从一开始就一直是这样，永远都没办法走出这间实验室，只不过是在遇见Linna姐姐之后才······",
            "next": "6_2a"
          },
          "6_3": {
            "a": "Leaf之前是用了一份血清才可以跟着Linna姐姐正常活动的，虽然还是很弱，但不会比现在更差了。",
            "next": "7"
          },
          "7": {
            "p": "···那你怎么突然又变回来了？",
            "next": "8"
          },
          "8": {
            "a": "因为Leaf想要变的更强。",
            "next": "8_2"
          },
          "8_2": {
            "a": "但是······Leaf的身体没办法继续承受更多了。",
            "next": "8_2a"
          },
          "8_3": {
            "a": "······",
            "next": "8_4"
          },
          "8_4": {
            "a": "Leaf需要一份可以让Leaf帮到Linna姐姐的血清。",
            "next": "9"
          },
          "9": {
            "p": "帮到她们？那要做到什么地步？",
            "next": "9_2"
          },
          "9_2": {
            "a": "Leaf要能打得过士兵先生。",
            "next": "9_3"
          },
          "9_3": {
            "p": "······那你的身体呢？你的身体真的还能承受吗？",
            "next": "10"
          },
          "10": {
            "a": "Leaf不在乎。",
            "next": "10_2"
          },
          "10_2": {
            "a": "Leaf和Linna姐姐认识了很多年。",
            "next": "10_3"
          },
          "10_3": {
            "a": "大部分时间，Leaf都在拖Linna姐姐的后腿，但是Linna姐姐和Leaf的家人还是愿意为Leaf清理避难所，帮助Leaf寻找药物。",
            "next": "10_4"
          },
          "10_4": {
            "a": "在她们的帮助下，Leaf才终于可以走出这间实验室，在外面生活。虽然那段时间并不长······但比在实验室里的日子要好一千倍。",
            "next": "10_5"
          },
          "10_5": {
            "a": "现在，Leaf不能在她们需要帮助的时候，反而还继续坐在这里了。",
            "next": "11"
          },
          "11": {
            "p": "我不确定我应不应该答应你这个·····",
            "next": "12"
          },
          "12": {
            "a": "Leaf可以把Leaf的钱全都给士兵先生。",
            "next": "13"
          },
          "13": {
            "options": [
              {
                "p": "去哪找？什么型号的？想要几瓶？",
                "next": "14"
              },
              {
                "p": "这不是钱的问题。",
                "next": "15"
              }
            ]
          },
          "14": {
            "a": "在这座实验室里应该会有很多线索，但是Leaf不知道那些血清还在不在，Linna姐姐之前为了找到它们花了很多时间。",
            "next": "18"
          },
          "15": {
            "a": "······那Leaf会自己出去找Linna姐姐。",
            "next": "15_2"
          },
          "15_2": {
            "a": "Leaf只是想要士兵先生帮忙。但士兵先生帮忙与否并不会改变Leaf的决定。",
            "next": "17"
          },
          "17": {
            "options": [
              {
                "p": "······好吧。",
                "next": "17a"
              },
              {
                "p": "绝对不行，我不会这样做。",
                "quit": true
              }
            ]
          },
          "18": {
            "p": "实验室是吧？我会多留意一下的。",
            "next": "19"
          },
          "19": {
            "a": "···嗯。",
            "next": "19_2"
          },
          "19_2": {
            "a": "······",
            "next": "19_3"
          },
          "19_3": {
            "a": "士兵先生······很奇怪。和Leaf之前遇到的人全都不同。",
            "next": "19_4"
          },
          "19_4": {
            "a": "所以······请不要死在外面。Leaf会等你回来的。",
            "next": "20"
          },
          "20": {
            "p": "嗯。",
            "next": "21",
            "complete": true
          },
          "21": {
            "quit": true,
            "p": "离开"
          },
          "6_2a": {
            "a": "······",
            "next": "6_3"
          },
          "8_2a": {
            "a": "用了更厉害的血清之后，Leaf虽然变强了一段时间，但之后身体却变的越来越差了。",
            "next": "8_3"
          },
          "17a": {
            "a": "嗯。",
            "next": "14"
          }
        }
      },
      "q232": {
        "start": "n0",
        "nodes": {
          "n0": {
            "a": "······",
            "next": "0"
          },
          "0": {
            "a": "暮生羽蝶。",
            "next": "1",
            "accept": true
          },
          "1": {
            "options": [
              {
                "p": "破碎流火。",
                "next": "2"
              },
              {
                "p": "歪比巴卜？",
                "next": "2"
              }
            ]
          },
          "2": {
            "a": "······",
            "next": "2a"
          },
          "3": {
            "p": "我是个倒霉的雇佣兵。",
            "next": "4"
          },
          "4": {
            "a": "我知道，她们最近都在讨论你的事情。",
            "next": "5"
          },
          "5": {
            "p": "我？",
            "next": "6"
          },
          "6": {
            "a": "当然。你不觉的自己太招摇了吗？",
            "next": "6_2"
          },
          "6_2": {
            "a": "大摇大摆的走进这座城市里，四处寻找那些不值得信任的人做你的盟友，同时还恨不得告诉全天下的人你在到处寻找泰拉集团的小秘密。",
            "next": "6_3"
          },
          "6_3": {
            "a": "如果没有她们，你早就是一具尸体了。",
            "next": "7"
          },
          "7": {
            "p": "呃······她们？遗弃者吗？为什么？",
            "next": "8"
          },
          "8": {
            "a": "······",
            "next": "8_2"
          },
          "8_2": {
            "a": "你知道的越少越好。如果真的想离开这里，就不要再继续打听任何相关的事情，也离泰拉集团越远越好。",
            "next": "9"
          },
          "9": {
            "p": "你有没有看过蝙蝠侠？",
            "next": "10"
          },
          "10": {
            "a": "······和她们一起看过旧的带子······",
            "next": "10a"
          },
          "11": {
            "p": "我这辈子最讨厌的就是谜语人。",
            "next": "11a"
          },
          "11a": {
            "a": "······",
            "next": "12"
          },
          "12": {
            "a": "···我以为你想告诉我你是布鲁斯韦恩。",
            "next": "13"
          },
          "13": {
            "p": "什么意思？",
            "next": "14"
          },
          "14": {
            "a": "······",
            "next": "15"
          },
          "15": {
            "p": "······",
            "next": "16"
          },
          "16": {
            "a": "···Leaf怎么样了？",
            "next": "17"
          },
          "17": {
            "p": "她看起来很好。但最近她想离开实验室，我在帮她找血清。",
            "next": "18"
          },
          "18": {
            "a": "······我已经找到了。这段时间我一直在做这件事情。",
            "next": "19"
          },
          "19": {
            "p": "···真的？",
            "next": "20"
          },
          "20": {
            "a": "当然。",
            "next": "20_2"
          },
          "20_2": {
            "a": "在中心区的银行里，有三个连着的办公窗口。",
            "next": "20_2a"
          },
          "21": {
            "p": "为什么你不自己交给Leaf？我觉的她看到你会很开心的。",
            "next": "22"
          },
          "22": {
            "a": "不。",
            "next": "22_2"
          },
          "22_2": {
            "a": "这其实就是我联系你的原因，我想要帮助Leaf······但我不能再看见她——或是她们之中的任何一个人了。",
            "next": "23"
          },
          "23": {
            "p": "···为什么？",
            "next": "24"
          },
          "24": {
            "a": "···我曾经是一名泰拉集团的实验体。过去经历的实验对我精神上的打击是毁灭性的。",
            "next": "24_2"
          },
          "24_2": {
            "p": "实验体？和Leaf一样？",
            "next": "24_3"
          },
          "24_3": {
            "a": "嗯。",
            "next": "24_3a"
          },
          "24_4": {
            "a": "那时候的我给Linna添了很多麻烦，在和她们相处的过程中才一点一点清醒过来。",
            "next": "24_5"
          },
          "24_5": {
            "a": "······但现在，Linna在继续向前，在我身边死去的人也越来越多。",
            "next": "24_5a"
          },
          "25": {
            "p": "···你们······遗弃者们，全部都是泰拉集团的实验体吗？",
            "next": "26"
          },
          "26": {
            "a": "是的。但这不是你需要担心的事情。",
            "next": "26_2"
          },
          "26_2": {
            "a": "你需要离我、离她们越远越好。",
            "next": "27"
          },
          "27": {
            "p": "如果我想要帮忙呢？",
            "next": "28"
          },
          "28": {
            "a": "你不想。",
            "next": "28_2"
          },
          "28_2": {
            "a": "我会帮助你离开这里，和Leaf一起。",
            "next": "28_3"
          },
          "28_3": {
            "a": "只要你答应我不再继续调查，也绝对不能抛下Leaf。我就可以试着为你得到两张通行证。",
            "next": "29"
          },
          "29": {
            "p": "通行证？离开这里的？如果你真的能做到，为什么不自己用？",
            "next": "30"
          },
          "30": {
            "a": "······",
            "next": "30_2"
          },
          "30_2": {
            "a": "我吗？",
            "next": "30_3"
          },
          "30_3": {
            "a": "一个狂躁症、精神分裂症患者，连环杀手，没有过去，甚至能够轻易一拳杀死他人的人···",
            "next": "30_4"
          },
          "30_4": {
            "a": "即使侥幸通过了重重安检，外面的世界真的还会有我的位置吗？",
            "next": "31"
          },
          "31": {
            "p": "如果你真的那么厉害，或许可以找一处森林活着。",
            "next": "32"
          },
          "32": {
            "a": "那样不算活着，更不算死去。相比这里的生活也没有任何区别。",
            "next": "32_2"
          },
          "32_2": {
            "a": "我不知道你的过去是怎么样的，雇佣兵。",
            "next": "32_3"
          },
          "32_3": {
            "a": "但泰拉集团早已抹除了我们这群人成为实验体之前的一切东西，名字、记忆、家人、证件，全都已经不复存在了。",
            "next": "32_4"
          },
          "32_4": {
            "a": "我们这群失败的、残破的、被死亡追赶着的人，没有属于自己的过去，也更没有任何未来可言。",
            "next": "33"
          },
          "33": {
            "p": "······如果你没有亲自尝试过。就不应该轻易否定自己的未来。",
            "next": "34"
          },
          "34": {
            "a": "······是吗。",
            "next": "34_2"
          },
          "34_2": {
            "a": "······",
            "next": "34_3"
          },
          "34_3": {
            "a": "Leaf也对我们说过类似的话。也只有她一个人，一直都在为我们逃离这里做准备。",
            "next": "34_4"
          },
          "34_4": {
            "a": "或许是的。或许确实是我们······亲手否定了我们自己的未来。",
            "next": "34_5"
          },
          "34_5": {
            "a": "但对我们来说，一切都已经太晚了。",
            "next": "34_6"
          },
          "34_6": {
            "a": "你们不同。",
            "next": "34_7"
          },
          "34_7": {
            "a": "那份血清可以让Leaf以正常人的身份活下去，也不会对她的身体有过多的损耗。",
            "next": "34_7a"
          },
          "34_8": {
            "a": "只有这一次。",
            "next": "34_9"
          },
          "34_9": {
            "a": "不要再做出错误的选择了。",
            "next": "35"
          },
          "35": {
            "p": "······喂？",
            "next": "36"
          },
          "36": {
            "a": "（只有无尽的杂音在回响）",
            "next": "37",
            "complete": true
          },
          "37": {
            "quit": true,
            "p": "离开"
          },
          "2a": {
            "p": "你那边什么情况？你改装的这东西还能转播的？",
            "next": "2b"
          },
          "2b": {
            "a": "···这是图片。让我们分清楚谁是谁用的，跟我没什么关系。",
            "next": "2c"
          },
          "2c": {
            "a": "······",
            "next": "2d"
          },
          "2d": {
            "a": "我是Lantern。",
            "next": "3"
          },
          "24_3a": {
            "a": "在一开始和Linna她们一起逃出实验室的时候，我还没办法很好的控制我的思绪。",
            "next": "24_3b"
          },
          "24_3b": {
            "a": "愤怒、绝望、狂躁，这些极端的情绪全都会在我最意想不到的时间不受控制的出现，甚至会让我伤害到我身边的人。",
            "next": "24_4"
          },
          "24_5a": {
            "a": "我能感受到过去的幽灵在不断地追赶着我，因此我才离开了她们，冒着失控的风险去见你们不是我想看到的。",
            "next": "25"
          },
          "10a": {
            "a": "···你什么意思？",
            "next": "11"
          },
          "20_2a": {
            "a": "今晚我会把血清放在中间那个被锁住的职员房间里，自己想办法去取，越快越好，别乱逛，那地方不安全。",
            "next": "21"
          },
          "34_7a": {
            "a": "不要再让她继续寻找Linna了，带她去海边，在那里住下，试着让她抛下过去，等准备好了，我会联系你的。",
            "next": "34_8"
          }
        }
      },
      "q233": {
        "start": "0",
        "nodes": {
          "0": {
            "a": "······",
            "next": "1",
            "accept": true
          },
          "1": {
            "p": "我找到你要的血清了。",
            "next": "2"
          },
          "2": {
            "a": "······真的？",
            "next": "3"
          },
          "3": {
            "options": [
              {
                "p": "（交给Leaf破碎者的遗产。）",
                "next": "4",
                "handover": true,
                "handoverQuest": "65a00000000000000000f1e2",
                "handoverCond": "65a00000000000000000f1e4",
                "needVar": "65a00000000000000000f1e6"
              },
              {
                "p": "（交给Leaf2型血清。）",
                "next": "4",
                "handover": true,
                "handoverQuest": "65a00000000000000000f1e3",
                "handoverCond": "65a00000000000000000f1e5",
                "needVar": "65a00000000000000000f1e7"
              },
              {
                "p": "离开",
                "texts": {
                  "en": "Leave",
                  "ru": "Уйти"
                },
                "quit": true
              }
            ]
          },
          "4": {
            "a": "······",
            "next": "4_2"
          },
          "4_2": {
            "a": "·····谢谢你。",
            "next": "4_3"
          },
          "4_3": {
            "a": "···谢谢你，士兵先生。",
            "next": "5"
          },
          "5": {
            "p": "不用谢我。这个和你要的是同一种吗？",
            "next": "6"
          },
          "6": {
            "a": "······嗯。Linna姐姐之前找给Leaf的也是这个样子。",
            "next": "6_2"
          },
          "6_2": {
            "a": "那···",
            "next": "6_3"
          },
          "6_3": {
            "a": "···那Leaf现在就要用血清了。",
            "next": "6_4"
          },
          "6_4": {
            "a": "这个生效可能会花很长时间······",
            "next": "6_4a"
          },
          "7": {
            "options": [
              {
                "p": "我现在最重要的事情就是看着Leaf。",
                "next": "8"
              },
              {
                "p": "好啊，等会就去。",
                "next": "8"
              }
            ]
          },
          "8": {
            "a": "（Leaf眨着眼看了看你）",
            "next": "8a"
          },
          "8_2": {
            "a": "······",
            "next": "8_2a"
          },
          "9": {
            "p": "嗯。",
            "next": "10"
          },
          "10": {
            "a": "······",
            "next": "10a"
          },
          "10_2": {
            "a": "Leaf······Leaf虽然已经没有很多钱剩下了，但是只要等以后离开这里了，Leaf永远都会和士兵先生分享的。",
            "next": "11"
          },
          "11": {
            "options": [
              {
                "p": "当然可以啦。",
                "next": "11a"
              },
              {
                "p": "等以后出去了我拿两亿给你花。",
                "next": "11a"
              },
              {
                "p": "以后的事以后再说。",
                "next": "11a"
              }
            ]
          },
          "11a": {
            "a": "嗯。",
            "next": "12"
          },
          "12": {
            "a": "······",
            "next": "12_2"
          },
          "12_2": {
            "a": "那个···士兵先生······",
            "next": "13"
          },
          "13": {
            "p": "嗯？",
            "next": "14"
          },
          "14": {
            "a": "······士兵先生···一直看着Leaf的话·····",
            "next": "14_2"
          },
          "14_2": {
            "a": "Leaf有些······",
            "next": "14_3"
          },
          "14_3": {
            "a": "······Leaf的头好像有些晕。而且·····脸好像也烧起来了一样······",
            "next": "14_4"
          },
          "14_4": {
            "a": "Leaf·····Leaf要去床上睡一觉了。",
            "next": "15"
          },
          "15": {
            "p": "好。",
            "next": "16"
          },
          "16": {
            "a": "士兵先生还要看着Leaf吗？",
            "next": "17"
          },
          "17": {
            "p": "嗯——你猜猜看？",
            "next": "18"
          },
          "18": {
            "a": "······",
            "next": "19"
          },
          "19": {
            "quit": true,
            "p": "离开"
          },
          "6_4a": {
            "a": "士兵先生可以先离开这里。Leaf不想打扰士兵先生做更重要的事情。",
            "next": "7"
          },
          "8a": {
            "a": "（看着你根本没有要走的意思，她缓缓低头，将那剂血清对准手腕，慢慢的注射了进去）",
            "next": "8_2"
          },
          "8_2a": {
            "p": "感觉怎么样？",
            "next": "8_2b"
          },
          "8_2b": {
            "a": "···Leaf说不清楚···",
            "next": "8_2c"
          },
          "8_2c": {
            "a": "但是···很熟悉。",
            "next": "8_2d"
          },
          "8_2d": {
            "a": "······",
            "next": "8_2e"
          },
          "8_2e": {
            "a": "我相信士兵先生。",
            "next": "8_2f"
          },
          "8_2f": {
            "a": "只需要再多等一会······Leaf就一定可以离开这里的。",
            "next": "9"
          },
          "10a": {
            "a": "士兵先生······要成为Leaf的家人吗？",
            "next": "10_2"
          }
        }
      },
      "q235": {
        "start": "0",
        "nodes": {
          "0": {
            "a": "······",
            "next": "1",
            "accept": true
          },
          "1": {
            "p": "Leaf？",
            "next": "2"
          },
          "2": {
            "a": "士兵先生·····Leaf觉的身体好像重了很多·····但是······",
            "next": "2_2"
          },
          "2_2": {
            "a": "（Leaf挥了一拳在你身上）",
            "next": "2_3"
          },
          "2_3": {
            "a": "士···士兵先生觉的痛吗？",
            "next": "3"
          },
          "3": {
            "options": [
              {
                "p": "好痛。",
                "next": "5"
              },
              {
                "p": "没感觉。",
                "next": "4"
              }
            ]
          },
          "4": {
            "a": "······是吗······",
            "next": "6"
          },
          "6": {
            "p": "骗你的，其实很痛。",
            "next": "5"
          },
          "5": {
            "a": "······真的？",
            "next": "5_2"
          },
          "5_2": {
            "a": "Leaf···Leaf就说练习功夫是有用的。",
            "next": "5_3"
          },
          "5_3": {
            "a": "士兵先生不跟着Leaf练的话，以后就等着被Leaf一拳打飞吧。",
            "next": "7"
          },
          "7": {
            "p": "我说好痛，你不应该先和我道歉吗？",
            "next": "8"
          },
          "8": {
            "a": "Leaf不信。",
            "next": "9"
          },
          "9": {
            "p": "那练习功夫就没用。",
            "next": "10"
          },
          "10": {
            "a": "······",
            "next": "10_2"
          },
          "10_2": {
            "a": "······对不起。",
            "next": "10_2a"
          },
          "11": {
            "p": "好。可以走远路吗？我们先离开这里吧。",
            "next": "12"
          },
          "12": {
            "a": "嗯。",
            "next": "12_2"
          },
          "12_2": {
            "a": "去哪里？",
            "next": "12_3"
          },
          "12_3": {
            "a": "Leaf想先去Linna姐姐的据点看看······",
            "next": "13"
          },
          "13": {
            "p": "去海边。",
            "next": "14"
          },
          "14": {
            "a": "海边？",
            "next": "15"
          },
          "15": {
            "p": "嗯，那里有一座房子，我们先住在那里。",
            "next": "15a"
          },
          "16": {
            "a": "Lantern姐姐······",
            "next": "16_2"
          },
          "16_2": {
            "a": "······",
            "next": "16_2a"
          },
          "16_3": {
            "a": "Leaf要去。",
            "next": "17"
          },
          "17": {
            "p": "那就走吧。",
            "next": "18"
          },
          "18": {
            "a": "（你握住了Leaf的手，一步一步和她穿过实验室，在电梯的震声中看到地表上的世界）",
            "next": "19"
          },
          "19": {
            "a": "（从实验室去往灯塔的路相当漫长，但注入血清之后，Leaf的体力出乎意料的好）",
            "next": "20"
          },
          "20": {
            "a": "（一路上的敌人都被你毫无悬念的解决掉，她也始终没有落下你半步，从头到尾都好奇的探头看着周围的一切）",
            "next": "21"
          },
          "21": {
            "a": "（在走到灯塔边缘的时候，你和她一起看见了大海）",
            "next": "22"
          },
          "22": {
            "a": "（傍晚的薄暮弥漫在你们身边，海风是咸的，带着独属于大海的彻骨冷意）",
            "next": "22_2"
          },
          "23": {
            "a": "（她渐渐的走在了你的前面，向着海边不停地迈着步，仿佛这是她此生第一次，也是最后一次看见大海）",
            "next": "24"
          },
          "24": {
            "a": "（最终她停了下来，站在原地轻轻闭上了眼睛，深深的，深深的吸了一口气）",
            "next": "25"
          },
          "25": {
            "a": "（这片早已被战火涤静的空气里，此刻却满是海水的咸味和暮霭的清冷）",
            "next": "26"
          },
          "26": {
            "a": "（她就这样站着，一动不动，像一具被大海风蚀了的雕像一般伫立在那里）",
            "next": "27"
          },
          "27": {
            "a": "（但当你正面看向她的时候，她也缓缓睁开了眼睛）",
            "next": "27_3"
          },
          "27_2": {
            "a": "······",
            "next": "28"
          },
          "28": {
            "a": "Leaf很开心。",
            "next": "28_2"
          },
          "28_2": {
            "a": "从来···都没有这么开心过。",
            "next": "28_3"
          },
          "28_3": {
            "a": "Leaf一定会和士兵先生一起······和Leaf的家人一起离开这里的。",
            "next": "28_4"
          },
          "28_4": {
            "a": "然后···Leaf要在更大的沙滩，和更大的海风面前这样站着。",
            "next": "29"
          },
          "29": {
            "p": "一定会的。",
            "next": "29_2",
            "complete": true
          },
          "30": {
            "quit": true,
            "p": "离开"
          },
          "22_2": {
            "a": "（在今夜这片区域里破天荒的没有任何枪声传出，只有潮水在冲刷地面时发出的遥远声响）",
            "next": "23"
          },
          "27_3": {
            "a": "（你能够看的出来，那具正在微微颤抖的身体，正无声的向你诉说着一件事情）",
            "next": "27_4"
          },
          "27_4": {
            "p": "Leaf？",
            "next": "27_2"
          },
          "29_2": {
            "a": "···嗯。",
            "next": "29_3"
          },
          "29_3": {
            "a": "Leaf一定······会带着大家一起离开这里。",
            "next": "30"
          },
          "10_2a": {
            "a": "对不起，士兵先生，打痛你了。",
            "next": "11"
          },
          "15a": {
            "a": "···不要。Leaf要去帮Linna姐姐。",
            "next": "15b"
          },
          "15b": {
            "p": "你确定能帮到她们吗？以你现在的力气？",
            "next": "15c"
          },
          "15c": {
            "a": "···Leaf········",
            "next": "15d"
          },
          "15d": {
            "a": "······",
            "next": "15e"
          },
          "15e": {
            "p": "我遇到Lantern了，她在帮你找解决办法，以后会联系我们，这段时间我们先去海边住一会？锻炼锻炼？",
            "next": "16"
          },
          "16_2a": {
            "a": "嗯。",
            "next": "16_3"
          }
        }
      }
    }
  }
""";
}
