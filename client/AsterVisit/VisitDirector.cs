using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;
using EFT;
using EFT.Dialogs;
using EFT.Quests;
using DialogSystem;

namespace AsterVisit;

// 注入到 IL2CPP 的持久 MonoBehaviour：负责借壳映射、访问状态机、
// 对话 traderId 分离（场景借壳、数据 Aster）、媒体背景部署/清理、壳 NPC 隐藏。
//
// 基线 = 实装 v2.8（内部 2.9.0）：零后台轮询，所有工作由 Harmony 补丁事件驱动：
//   选中商人 -> 映射注入 + 按钮可点性（一次性）
//   NarrateController.Show -> 访问开始 + 背景部署
//   NPCObject.Awake -> 壳 NPC 隐藏（事件，不再 FindObjectsOfType）
//   NarrateController.Hide/Unload/FinishNarrate -> 进入退出保持
//   NarrateLoadingScreen.Close -> 清理（事件主路径）
//   硬超时仅作一次性协程兜底（睡 N 秒只检查一次，非每秒轮询）
//
// v2.8.1 新增「对话级媒体」：BaseTraderDialogController.SetCurrentDialog 补丁驱动，
// 当前对话元素命中 media_rules.json 规则时切换背景图并循环播放音乐；
// 对话切走 / 访问结束 / 背景销毁时自动还原默认媒体并停音乐。
public class VisitDirector : MonoBehaviour
{
    public static VisitDirector Instance;

    public VisitDirector(IntPtr ptr) : base(ptr) { }
    public VisitDirector() { }

    public static VisitConfig Cfg;
    public static string PluginDir;

    // ---------- 状态 ----------
    private bool _asterActive;          // 当前是否为 Aster 借壳访问（已进入 narrate）
    private bool _asterSelected;        // 商人界面当前选中的是否为 Aster（仅用于按钮/UI，不再单独作为激活依据）
    // 一次性入口意图：邀请点击 / 点击访问按钮后 20s 内有效，NarrateController.Show 激活时消费。
    private const float EntryIntentWindow = 20f;
    private float _inviteIntentUntil;
    private float _buttonIntentUntil;
    private string _lastInviteTraderId = "";
    private float _lastInviteAt = -999f;
    private bool _narrateShown;         // NarrateController.Show 已触发（场景开始加载）
    private bool _dialogScreenShown;    // ShowDialogScreen 已触发（对话 UI 即将显示）
    private bool _bgDeployed;
    private GameObject _bgGo;
    private RawImage _raw;
    private VideoPlayer _vp;
    private MediaLoader _media;
    private bool _usesVideo;
    private Texture2D _imgTex;
    private RenderTexture _rt;         // 视频用：一次性赋值给 RawImage，不再每帧轮询 texture

    // 借壳映射注入状态：v4.2.2 起不再需要一次性守卫（见 EnsureMapping，每次校验自愈）

    // ---- 访问按钮金色（attention）：Aster 有可接/进行中任务时点亮 ----
    // v2.9：QuestController 从商人界面（TraderScreensGroup 私有属性）缓存，
    // 每次访问按钮 Init 时按 profile 任务状态现算，无后台轮询。
    private QuestController _questController;
    private bool _questCtrlTried;

    // 加载屏改名的生效截止时间（进入与离开都会设置，覆盖整个加载/卸载阶段）
    private float _nameFixUntil;

    // ---- 退出保持（事件驱动，零周期检测）----
    // 离开后不立即清理：黑底与 NPC 隐藏保持到「退出加载界面关闭」事件
    // （NarrateLoadingScreen.Close = 场景切换完成、借壳场景已卸载的信号），
    // 事件触发即一次性清理。一次性协程仅作单次兜底上限（防 Close 事件丢失）。
    private bool _exiting;             // 是否处于退出保持期

    // 被我们禁用渲染的壳 NPC 渲染器，用于还原（只隐藏模型，不禁用对象，避免影响 Narrate 动画）
    private readonly HashSet<Renderer> _hiddenRenderers = new HashSet<Renderer>();

    // ---------- v2.8.1 对话级媒体 ----------
    private DialogMediaRule _activeRule;   // 当前生效的规则（null = 默认媒体）
    private Texture2D _taskTex;            // 规则背景图纹理（与默认 _imgTex 并存，还原时销毁）
    private AudioSource _music;            // 挂在常驻 Director host 上的音乐源（不随背景销毁，保证退出淡出完整）
    private bool _videoPausedForTask;      // 默认背景是视频时，规则期间暂停、还原时续播

    // ---------- v4.7.0 对话内逐行切图/切歌 ----------
    private BaseTraderDialog _lineDialog;
    private Il2CppSystem.Action<BaseTraderDialogLine> _lineHandler;
    private Texture2D _stepTex;            // 逐行切图纹理（与对话级 _taskTex 分开，还原时销毁）
    private int _musicReqSeq;              // 音乐请求代数：停歌/新切歌会作废在途异步回调
    // 统一音乐淡入/淡出：单 AudioSource，1 秒渐变；切歌 = 淡出 → 换 clip → 淡入
    private const float MusicFadeSeconds = 1.0f;
    private bool _musicFading;
    private bool _musicFadingOut;
    private float _musicFadeElapsed;
    private float _musicFadeFrom;
    private float _musicFadeTo;
    private AudioClip _pendingMusicClip;
    private float _pendingMusicVolume;

    // ---------- v2.8.2 默认访问 BGM ----------
    // 进入访问时预载，ShowDialogScreen（真正进入访问界面）时播放；
    // 规则音乐命中时让位，对话切走切回，离开停止。
    private AudioClip _bgmClip;            // BGM 音频（跨访问缓存，避免每次访问重新解码）
    private string _bgmPath;               // 已缓存 clip 对应的文件全路径（配置换歌时触发重载）
    private bool _bgmLoading;              // 在途解码标志（解码期间跳过重复发起）
    // v4.3.0：常驻 keeper AudioSource（挂 DontDestroyOnLoad host 上）持有 BGM clip，
    // 防场景 UnloadUnusedAssets 回收（节点音乐会把 BGM 顶出 _music.clip）。
    private AudioSource _keeper;

    // ---------- v4.1.0 原生 OnDialogChanged 事件订阅 ----------
    private ClientBackendDialogController _dialogCtrl;
    private Il2CppSystem.Action<BaseTraderDialog> _dialogChangedHandler;
    private bool _dialogChangedSubscribed;

    // ---------- v4.1.0 退出 Close 丢失的一次性兜底 ----------
    private bool _exitFallbackArmed;
    private float _exitFallbackAt;

    private void Awake()
    {
        Instance = this;
    }

    // ============================================================
    //  借壳映射：把 AsterTraderId 注入 TraderIdToType -> ShellTraderType
    //  这只决定"3D 场景/动画"用哪个原版商人；对话数据在 StartDialog 里
    //  通过 MaybeRewriteTraderId 强制改回 AsterId。
    //  v4.2.2：TraderIdToType 是游戏的静态字典，可能被游戏自身或其他插件
    //  在任意时刻整体重建（重建后 Aster 条目丢失，点击"访问"即抛
    //  KeyNotFoundException）。旧版一次性布尔守卫"成功过就永不再查"，
    //  字典一重建就再也回不来。现在改为「每次事件读最新字典实例 → 校验 →
    //  缺则回注」，事件驱动、无后台轮询、可自愈。
    // ============================================================
    public void EnsureMapping()
    {
        try
        {
            var ro = EFT.Profile.TraderInfo.TraderIdToType;
            if (ro == null) return; // 主菜单/profile 尚未就绪，等下一个事件再试

            var dict = new Il2CppSystem.Collections.Generic.Dictionary<MongoID, EFT.Profile.ETraderType>(ro.Pointer);
            var asterId = new MongoID(Cfg.AsterTraderId);
            var shellType = (EFT.Profile.ETraderType)Cfg.ShellTraderType;

            if (!dict.ContainsKey(asterId))
            {
                dict.Add(asterId, shellType);
                Plugin.LogInfo("[AsterVisit] 借壳映射注入/回注（TraderIdToType 总数=" + dict.Count + "）");
            }
            else if (dict[asterId] != shellType)
            {
                dict[asterId] = shellType;
                Plugin.LogInfo("[AsterVisit] 借壳映射被外部改写，已校正为 " + shellType);
            }

            if (!dict.ContainsKey(asterId))
                Plugin.LogError("[AsterVisit] 映射回注后校验失败！");
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] 借壳映射注入异常: " + e);
        }
    }

    // ============================================================
    //  patch 入口
    // ============================================================
    // 商人界面选中某商人：记录当前是否 Aster（用于访问识别）；
    // 选中 Aster 时一次性做：借壳映射 + 强制访问按钮可点（事件驱动，不轮询）。
    public void SetTraderSelected(string traderId)
    {
        if (traderId == null) return;
        bool isAster = traderId == Cfg.AsterTraderId;
        if (isAster != _asterSelected)
        {
            _asterSelected = isAster;
            Plugin.LogInfo("[AsterVisit] 选中商人=" + traderId + "  isAster=" + isAster);
        }
        _inviteIntentUntil = 0f;
        _buttonIntentUntil = 0f;
        _lastInviteTraderId = "";
        if (isAster)
        {
            // v4.8.0：不再强制访问按钮可点。服务端已在 profile 返回前补齐
            // TradersInfo[AsterId].DialogueAvailable=true / Unlocked=true，
            // 客户端原生就会点亮访问按钮（与 Prapor/Therapist/Ragman 一致）。
            // 原先的 ForceButtonInteractable() 直接改写底层 _defaultUIButton.Interactable=true，
            // 切到下一个商人时不被原版 Init 重置，导致"强制访问延续到下一个商人"的 bug——已移除。
            EnsureMapping();
        }
    }

    public bool AsterSelected => _asterSelected;

    // 邀请点击：只有 TraderId 指向 Aster 才武装意图；点击其他邀请会清掉 Aster 残留意图。
    public void OnInviteClicked(string traderId)
    {
        if (string.IsNullOrEmpty(traderId)) return;
        _lastInviteTraderId = traderId;
        _lastInviteAt = Time.unscaledTime;
        if (traderId == Cfg.AsterTraderId)
        {
            _inviteIntentUntil = Time.unscaledTime + EntryIntentWindow;
            _buttonIntentUntil = 0f;
            Plugin.LogInfo("[AsterVisit] 邀请入口武装(TraderId=" + traderId + ")，等待对话链路（" + EntryIntentWindow + "s）");
        }
        else
        {
            if (_inviteIntentUntil > 0f)
                Plugin.LogInfo("[AsterVisit] 其他邀请点击(TraderId=" + traderId + ")，作废旧邀请意图");
            _inviteIntentUntil = 0f;
        }
    }

    // 点击访问按钮：只有当前选中 Aster 才武装按钮意图；点其他商人访问按钮时清掉残留。
    public void OnAccessButtonClicked()
    {
        if (_asterSelected)
        {
            _buttonIntentUntil = Time.unscaledTime + EntryIntentWindow;
            _inviteIntentUntil = 0f;
            _lastInviteTraderId = "";
            Plugin.LogInfo("[AsterVisit] 访问按钮入口武装(TraderId=" + Cfg.AsterTraderId + ")");
        }
        else
        {
            _buttonIntentUntil = 0f;
        }
    }

    private bool RecentOtherInvite()
    {
        return !string.IsNullOrEmpty(_lastInviteTraderId)
            && _lastInviteTraderId != Cfg.AsterTraderId
            && (Time.unscaledTime - _lastInviteAt) < 5f;
    }

    // ============================================================
    //  访问按钮金色（v2.9）：缓存商人界面的 QuestController，
    //  按钮可点性补丁调用 AsterHasImportantContent() 现算。
    // ============================================================
    public void CaptureQuestController(object screensGroup)
    {
        if (_questController != null || _questCtrlTried) return;
        try
        {
            _questController = Traverse.Create(screensGroup).Property("QuestController").GetValue<QuestController>();
            Plugin.LogInfo("[AsterVisit] QuestController 缓存: " + (_questController != null ? "成功" : "null"));
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] CaptureQuestController 异常: " + e);
        }
        finally
        {
            _questCtrlTried = true;
        }
    }

    // Aster 是否有「重要内容」：任一 Aster 任务的客户端状态为
    // AvailableForStart（可接）或 Started（进行中）
    public bool AsterHasImportantContent()
    {
        QuestController qc = _questController;
        if (qc == null) return false;
        try
        {
            QuestBook book = qc.Quests;
            if (book == null) return false;

            // QuestBook 的 IEnumerable<T> 是 il2cpp 泛型接口，包装类上不可直接转换，
            // 用反射取枚举器逐个访问（运行期类型确定，仅 ~百次调用）
            object bookObj = book;
            var enObj = AccessTools.Method(bookObj.GetType(), "GetEnumerator")?.Invoke(bookObj, null);
            if (enObj == null) return false;
            var tEn = enObj.GetType();
            var miMoveNext = AccessTools.Method(tEn, "MoveNext");
            var piCurrent = AccessTools.Property(tEn, "Current");
            if (miMoveNext == null || piCurrent == null) return false;

            while (true)
            {
                object b = miMoveNext.Invoke(enObj, null);
                if (b is not bool mv || !mv) break;
                try
                {
                    Quest q = piCurrent.GetValue(enObj) as Quest;
                    if (q == null || ReferenceEquals(q, null)) continue;
                    QuestTemplate tpl = q.Template;
                    if (tpl == null || ReferenceEquals(tpl, null)) continue;
                    if (tpl.TraderId != Cfg.AsterTraderId) continue;
                    EQuestStatus st = q.QuestStatus;
                    if (st == EQuestStatus.AvailableForStart || st == EQuestStatus.Started)
                        return true;
                }
                catch { }
            }
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] AsterHasImportantContent 异常: " + e);
        }
        return false;
    }

    // 真实访问链路第一个方法：NarrateController.Show(vendor, dialogId)。
    // vendor 此时已是借壳商人（由 TraderIdToType 映射）。只要当前选中的是 Aster，
    // 即判定本次 narrate 为 Aster 访问——这是激活的权威时机。
    public void OnNarrateStart(EFT.Profile.ETraderType vendor)
    {
        EnsureMapping();
        float now = Time.unscaledTime;
        bool byInvite = now < _inviteIntentUntil;
        bool byButton = now < _buttonIntentUntil;
        bool bySelect = _asterSelected && !RecentOtherInvite();
        Plugin.LogInfo("[AsterVisit] NarrateController.Show vendor=" + vendor + " (" + (int)vendor + ")"
            + " asterSelected=" + _asterSelected + " invite=" + byInvite + " button=" + byButton);

        // 壳不匹配（例如 Leaf=Therapist / Lantern=Skier 或原版商人）绝不激活。
        if (vendor != (EFT.Profile.ETraderType)Cfg.ShellTraderType)
            return;
        if (!(byInvite || byButton || bySelect))
        {
            if (!_asterActive && (_asterSelected || byInvite || byButton))
                Plugin.LogInfo("[AsterVisit] 无 Aster 入口意图（可能为真实的 Ragman 访问）→ 不激活");
            return;
        }
        if (_asterActive) return;

        {
            // 跨插件访问互斥：Aster=Ragman，Leaf=Therapist，Lantern=Skier；锁保留防异常并存。
            if (!VisitShared.VisitArbiter.TryClaim("AsterVisit"))
            {
                Plugin.LogInfo("[AsterVisit] 访问锁被 " + VisitShared.VisitArbiter.CurrentOwner
                    + " 持有 → 本次 Show 不激活（借壳=" + vendor + "）");
                return;
            }
            _inviteIntentUntil = 0f;
            _buttonIntentUntil = 0f;
            _lastInviteTraderId = "";

            // 进入加载阶段，加载屏改名时间窗覆盖整个加载（约 7~10s）。
            // v4.4.0：时间窗从方法开头移入激活分支——此前无条件开窗，Lantern/Leaf 的 Show
            // 也会开 15s 改名窗，导致「Aster 加载名到处乱飞」（12-05 实机日志实证）。
            _nameFixUntil = Time.unscaledTime + 15.0f;

            if (_exiting)
            {
                // 上一次退出保持未结束（快速再次访问）：背景层若还活着则直接继续使用
                _exiting = false;
                if (_bgGo == null) _bgDeployed = false;
            }
            else
            {
                _bgDeployed = false;
            }
            _asterActive = true;
            _narrateShown = true;
            _dialogScreenShown = false;
            _hiddenRenderers.Clear(); // 上一场景的渲染器引用已随场景销毁，清掉死引用

            // v4.1.0：新一次访问重置事件订阅/兜底（订阅在 StartDialog postfix 完成）
            _dialogChangedSubscribed = false;
            _exitFallbackArmed = false;

            // v2.8.1：进入访问时重读媒体规则（支持不改代码直接改 media_rules.json）
            DialogMediaRules.Load(PluginDir);

            Plugin.LogInfo("[AsterVisit] ===== 开始 Aster 访问（3D 借壳=" + vendor + "，对话数据=Aster） =====");
            DeployBackground(); // 事件驱动：直接部署一次
            // 进入访问时预载 BGM（后台解码），ShowDialogScreen 时才播放
            StartBgm("进入访问（预载）");
        }
    }

    // ShowDialogScreen(source, npc, dialogId)：对话 UI 即将显示 = 真正进入访问界面
    public void OnShowDialogScreen(EFT.Profile.ETraderType source)
    {
        if (!_asterActive) return;
        _dialogScreenShown = true;
        Plugin.LogInfo("[AsterVisit] ShowDialogScreen source=" + source + "（进入访问界面，播放 BGM）");
        // 加载结束进入访问界面，主菜单音乐自然停掉，此时播放默认 BGM
        StartBgm("进入访问界面");
    }

    // 47888：ShowDialogScreen 不再被调用，改由 ShowTraderDialogScreen 标记"对话 UI 已显示"
    public void OnDialogUIShown()
    {
        if (!_asterActive) return;
        if (!_dialogScreenShown)
        {
            _dialogScreenShown = true;
            Plugin.LogInfo("[AsterVisit] 对话 UI 已显示（ShowTraderDialogScreen），尝试播放默认 BGM");
            StartBgm("进入访问界面");
        }
    }

    // NarrateLoadingScreen.Show：进入与退出各调一次。
    // 若对话 UI 已显示过（_dialogScreenShown==true）且仍在访问，此次 Show 即退出开始。
    public void OnLoadingScreenShowing()
    {
        if (_asterActive && _dialogScreenShown)
        {
            Plugin.LogInfo("[AsterVisit] 检测到退出加载屏 Show（对话 UI 已显示）→ 进入退出保持");
            OnNarrateEnding();
        }
    }

    // StartDialog postfix：捕获对话控制器，订阅原生 OnDialogChanged 事件。
    public void OnDialogControllerReady(ClientBackendDialogController ctrl)
    {
        if (!_asterActive) return;
        if (ctrl == null || ReferenceEquals(ctrl, null)) return;
        _dialogCtrl = ctrl;
        if (!_dialogChangedSubscribed)
        {
            try
            {
                _dialogChangedHandler = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<BaseTraderDialog>>(
                    new Action<BaseTraderDialog>(OnDialogChangedEvent));
                ctrl.add_OnDialogChanged(_dialogChangedHandler);
                _dialogChangedSubscribed = true;
                Plugin.LogInfo("[AsterVisit] 已订阅控制器 OnDialogChanged 事件");
            }
            catch (Exception e)
            {
                Plugin.LogError("[AsterVisit] 订阅 OnDialogChanged 失败: " + e);
            }
        }
        // 立即按当前对话应用一次媒体（初始元素的事件可能早于订阅）
        try
        {
            BaseTraderDialog cur = ctrl.CurrentDialog;
            if (cur != null && !ReferenceEquals(cur, null)) OnDialogChanged(cur);
        }
        catch { }
    }

    // 原生事件回调：当前对话元素变化
    private void OnDialogChangedEvent(BaseTraderDialog dialog)
    {
        try { OnDialogChanged(dialog); }
        catch (Exception e) { Plugin.LogError("[AsterVisit] OnDialogChangedEvent 异常: " + e); }
    }

    // 任何 narrate 结束（Hide/Unload/FinishNarrate）。
    // 进入"退出保持"——黑底与 NPC 隐藏继续保持，直到检测到
    // 借壳场景卸载完成（加载界面消失），再一次性清理；
    // 一次性协程仅作单次兜底上限。
    public void OnNarrateEnding()
    {
        if (_asterActive || _exiting)
        {
            // v2.8.1：离开立即停任务音乐并还原默认媒体（背景层本身保持到清理，用于盖住卸载）
            RevertTaskMedia("访问结束", backToBgm: false); // v2.8.2：离开不切回 BGM
            StopMusic(); // v2.8.2：默认 BGM 一并停止（RevertTaskMedia 在无规则时是空操作）
            _nameFixUntil = Time.unscaledTime + Math.Max(12.0f, (float)Cfg.ExitHoldSeconds + 8.0f);
            if (!_exiting)
            {
                _exiting = true;
                _narrateShown = false;
                _dialogScreenShown = false;
                _asterActive = false;
                _inviteIntentUntil = 0f;
                _buttonIntentUntil = 0f;
                _lastInviteTraderId = "";
                VisitShared.VisitArbiter.Release("AsterVisit"); // v4.4.0：访问结束即释放锁

                // v4.1.0：退订 OnDialogChanged（控制器可能在退出后释放）
                UnsubscribeDialogChanged();

                // v4.1.0：为 Close 丢失武装一次性兜底（仅在退出期间由 Update 检查一次）
                _exitFallbackArmed = true;
                _exitFallbackAt = Time.unscaledTime;

                Plugin.LogInfo("[AsterVisit] ===== Aster 访问结束，进入退出保持（LoadingScreen.Close 事件驱动清理） =====");
            }
        }
    }

    private void UnsubscribeDialogChanged()
    {
        try
        {
            if (_dialogCtrl != null && !ReferenceEquals(_dialogCtrl, null) && _dialogChangedHandler != null)
                _dialogCtrl.remove_OnDialogChanged(_dialogChangedHandler);
        }
        catch { }
        _dialogChangedHandler = null;
        _dialogChangedSubscribed = false;
    }

    // 加载屏改名是否应生效：仅依赖时间窗（进入加载 + 离开卸载阶段），
    // 不靠任何轮询。
    private bool NameFixActive => Time.unscaledTime < _nameFixUntil;

    // ============================================================
    //  加载界面改名：NarrateLoadingScreen.Show(string ownerName)
    //  借壳时原版会显示借壳商人的名字，这里改成 AsterDisplayName。
    //  仅靠 Show 的 ref 改写（日志证实有效），不再做任何轮询查找。
    // ============================================================
    public void MaybeRewriteLoadingName(ref string name)
    {
        if (!NameFixActive) return;
        // v4.4.0：锁被其他访问插件持有时绝不抢改名（三家共享同一加载屏入参）
        string lockHolder = VisitShared.VisitArbiter.HeldByOther("AsterVisit");
        if (lockHolder != null)
        {
            Plugin.LogInfo("[AsterVisit] 加载屏改名跳过（访问锁被 " + lockHolder + " 持有）");
            return;
        }
        try
        {
            string want = Cfg.AsterDisplayName;
            if (name != want)
            {
                Plugin.LogInfo("[AsterVisit] 加载界面原名 '" + name + "' -> '" + want + "'");
                name = want;
            }
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] MaybeRewriteLoadingName 异常: " + e);
        }
    }

    // ============================================================
    //  对话数据分离：所有按 traderId 拉取对话数据的入口都会经过这里。
    //  3D 场景借壳（vendor=Ragman）会让上游把 traderId 反查成借壳 id；
    //  一旦在 Aster 访问期间发现借壳 id 泄漏，立即改写回 AsterId。
    //  仅在 _asterActive 时生效，绝不影响其他商人。
    // ============================================================
    public void MaybeRewriteTraderId(ref MongoID id, string where)
    {
        if (!_asterActive) return;
        try
        {
            // v4.4.0：锁被其他访问插件持有时，自己可能处于误激活残留态——改写会污染
            // 他人对话数据 → 清场让位（复用退出链路）。
            string lockHolder = VisitShared.VisitArbiter.HeldByOther("AsterVisit");
            if (lockHolder != null)
            {
                Plugin.LogInfo("[AsterVisit] [" + where + "] 访问锁被 " + lockHolder + " 持有 → 不改写，清场让位");
                OnNarrateEnding();
                return;
            }
            string s = SafeId(id);
            if (s == Cfg.ShellTraderId)
            {
                Plugin.LogInfo("[AsterVisit] [" + where + "] 借壳 traderId 泄漏=" + s + " → 改写为 Aster " + Cfg.AsterTraderId);
                id = new MongoID(Cfg.AsterTraderId);
                Plugin.LogInfo("[AsterVisit] [" + where + "] 改写后实际值=" + SafeId(id));
            }
            else
            {
                Plugin.LogInfo("[AsterVisit] [" + where + "] traderId=" + s + "（保持，非借壳 id）");
            }
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] MaybeRewriteTraderId(" + where + ") 异常: " + e);
        }
    }

    // 仅记录某入口的 traderId（不修改），用于诊断
    public void LogTraderId(MongoID id, string where)
    {
        if (!_asterActive) return;
        try { Plugin.LogInfo("[AsterVisit] [" + where + "] traderId=" + SafeId(id)); }
        catch { }
    }

    // MongoID 是 il2cpp 值类型且重载了 ==（对 null 会 NRE），统一安全取字符串
    public static string SafeId(MongoID id)
    {
        if (ReferenceEquals(id, null)) return "<null>";
        try { return id.ToString(); }
        catch { return "<err>"; }
    }

    // ============================================================
    //  v4.8.0 起：ForceButtonInteractable 已移除。
    //  原因：它用 FindObjectsOfType<DialogStartButton> 把当前场景里所有按钮的
    //  _defaultUIButton.Interactable 直接改成 true，绕过原版 Init，切到下一个商人时
    //  不被重置 → 无法访问的商人也亮起访问按钮并被访问。
    //  现在 Aster 的可访问性由服务端 TradersInfo[AsterId].DialogueAvailable=true 原生驱动，
    //  与 Prapor/Therapist/Ragman 完全一致，不需要客户端强制。
    // ============================================================

    // ============================================================
    //  NPC 创建事件（NPCObject.Awake postfix）：隐藏借壳商人 NPC。
    //  只禁用渲染器，保持对象/动画/组件活跃，避免影响 NarrateController 对 NPC 的引用。
    //  仅在 Aster 访问期间且是借壳商人时生效。
    // ============================================================
    public void OnShellNpcAwaked(NPCObject npc)
    {
        if (!_asterActive || !Cfg.HideShellNpc) return;
        try
        {
            if (npc == null || ReferenceEquals(npc, null)) return;
            if ((int)npc._npc != Cfg.ShellTraderType) return;
            if (ReferenceEquals(npc.gameObject, null)) return;

            var rends = npc.gameObject.GetComponentsInChildren<Renderer>(true);
            foreach (var r in rends)
            {
                if (ReferenceEquals(r, null) || _hiddenRenderers.Contains(r)) continue;
                if (r.enabled)
                {
                    r.enabled = false;
                    _hiddenRenderers.Add(r);
                }
            }
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] OnShellNpcAwaked 异常: " + e);
        }
    }

    // ============================================================
    //  v2.8.1 对话级媒体：SetCurrentDialog 补丁入口。
    //  当前对话元素命中 media_rules.json 规则 -> 切背景/放音乐；
    //  切到未命中的对话（如回到主菜单）-> 还原默认媒体并停音乐。
    // ============================================================
    public void OnDialogChanged(BaseTraderDialog dialog)
    {
        if (!_asterActive) return;
        if (dialog == null || ReferenceEquals(dialog, null)) return;
        string id;
        try { id = SafeId(dialog.Id); }
        catch { return; }

        DialogMediaRule rule = DialogMediaRules.Find(id);
        if (rule != null)
        {
            if (!ReferenceEquals(_activeRule, rule)) ApplyTaskMedia(rule);
        }
        else if (_activeRule != null)
        {
            RevertTaskMedia("对话切走 " + id);
        }
        SubscribeLineSteps(dialog, rule);
    }

    // ============================================================
    //  v4.7.0 对话内逐行切图/切歌：BaseTraderDialog.OnExecuteLine
    // ============================================================
    private void SubscribeLineSteps(BaseTraderDialog dialog, DialogMediaRule rule)
    {
        UnsubscribeLineSteps();
        if (rule == null || rule.Steps.Count == 0 || dialog == null || ReferenceEquals(dialog, null)) return;
        try
        {
            _lineDialog = dialog;
            _lineHandler = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Action<BaseTraderDialogLine>>(
                new Action<BaseTraderDialogLine>(OnLineExecuted));
            dialog.add_OnExecuteLine(_lineHandler);
            Plugin.LogInfo("[AsterVisit] 已订阅逐行媒体: dialog=" + SafeId(dialog.Id) + " steps=" + rule.Steps.Count);
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] 订阅 OnExecuteLine 失败: " + e);
            _lineDialog = null;
            _lineHandler = null;
        }
    }

    private void UnsubscribeLineSteps()
    {
        if (_lineDialog != null && !ReferenceEquals(_lineDialog, null) && _lineHandler != null)
        {
            try { _lineDialog.remove_OnExecuteLine(_lineHandler); } catch { }
        }
        _lineDialog = null;
        _lineHandler = null;
        // v4.7.3：这里绝对不能销毁 _stepTex！
        // SPT 客户端每推进一行都会重新 SetCurrentDialog -> OnDialogChanged -> 重新订阅逐行事件；
        // 原来在这里 Destroy(_stepTex) 会把刚显示一行的图片纹理销毁，导致下一行 RawImage 失去贴图、直接露出 Ragman。
        // 逐行图只在换下一张图（ApplyStep）或还原/退出（RevertTaskMedia / DestroyBackground）时销毁。
    }

    private void DestroyStepTexture()
    {
        if (_stepTex != null && !ReferenceEquals(_stepTex, null))
        {
            try { UnityEngine.Object.Destroy(_stepTex); } catch { }
            _stepTex = null;
        }
    }

    private void OnLineExecuted(BaseTraderDialogLine line)
    {
        try
        {
            DialogMediaRule rule = _activeRule;
            if (rule == null || rule.Steps.Count == 0 || _raw == null || ReferenceEquals(_raw, null)) return;
            if (line == null || ReferenceEquals(line, null)) return;
            string lineId;
            try { lineId = SafeId(line.Template.Id); } catch { return; }
            DialogMediaStep step = rule.FindStep(lineId);
            if (step == null) return;
            ApplyStep(step, lineId);
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] OnLineExecuted 异常: " + e);
        }
    }

    private void ApplyStep(DialogMediaStep step, string lineId)
    {
        try
        {
            // ---- 图片 ----
            bool changeImage = step.HasImage && !step.KeepImage;
            if (changeImage && _raw != null && !ReferenceEquals(_raw, null))
            {
                if (_stepTex != null && !ReferenceEquals(_stepTex, null))
                {
                    try { UnityEngine.Object.Destroy(_stepTex); } catch { }
                    _stepTex = null;
                }
                if (string.IsNullOrEmpty(step.Image))
                {
                    // 还原旧版机制：RawImage.texture=null 回退内置白贴图，再以 color=黑色铺满整屏。
                    _raw.texture = null;
                    _raw.color = Color.black;
                    Plugin.LogInfo("[AsterVisit] 逐行切图[纯黑] 行=" + lineId);
                }
                else
                {
                    string imgPath = Path.Combine(Path.Combine(PluginDir, Cfg.MediaDir), step.Image);
                    Texture2D tex = MediaLoader.LoadImageTexture(imgPath);
                    if (tex == null || ReferenceEquals(tex, null))
                    {
                        Plugin.LogError("[AsterVisit] 逐行切图图片加载失败，退回纯黑: " + imgPath);
                        _raw.texture = null;
                        _raw.color = Color.black;
                    }
                    else
                    {
                        _stepTex = tex;
                        _raw.texture = tex;
                        _raw.color = Color.white;
                        Plugin.LogInfo("[AsterVisit] 逐行切图[" + step.Image + "] 行=" + lineId);
                    }
                }
            }

            // ---- 音乐 ----
            if (step.StopMusic)
            {
                StopMusic();
                Plugin.LogInfo("[AsterVisit] 逐行音乐[停止] 行=" + lineId);
            }
            else if (!string.IsNullOrEmpty(step.Music))
            {
                string musPath = Path.Combine(Path.Combine(PluginDir, Cfg.MediaDir), step.Music);
                // 规则里只写 manifest 登记的 clipName（如 aster_hinorefune），由 AudioBundleLoader 按 clipName 映射到 bundle，
                // 不要求原 mp3 文件存在。
                if (File.Exists(musPath) || AudioBundleLoader.HasBundleFor(musPath))
                {
                    StopMusic();
                    LoadMusicAsync(musPath, step.Volume);
                }
                else
                {
                    Plugin.LogError("[AsterVisit] 逐行音乐文件/bundle 不存在: " + musPath);
                }
            }
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] ApplyStep 异常: " + e);
        }
    }

    private void ApplyTaskMedia(DialogMediaRule rule)
    {
        try
        {
            _activeRule = rule;

            // 背景图
            if (!string.IsNullOrEmpty(rule.Image) && _raw != null)
            {
                string imgPath = Path.Combine(Path.Combine(PluginDir, Cfg.MediaDir), rule.Image);
                Texture2D tex = MediaLoader.LoadImageTexture(imgPath);
                if (tex != null)
                {
                    if (_usesVideo && _vp != null)
                    {
                        try { _vp.Pause(); _videoPausedForTask = true; } catch { }
                    }
                    if (_taskTex != null) UnityEngine.Object.Destroy(_taskTex);
                    _taskTex = tex;
                    _raw.texture = tex;
                    _raw.color = Color.white;
                    DestroyStepTexture();
                    Plugin.LogInfo("[AsterVisit] 任务媒体: 背景 -> " + rule.Image);
                }
            }

            // 背景音乐
            StopMusic();
            if (!string.IsNullOrEmpty(rule.Music))
            {
                string musPath = Path.Combine(Path.Combine(PluginDir, Cfg.MediaDir), rule.Music);
                if (File.Exists(musPath) || AudioBundleLoader.HasBundleFor(musPath))
                {
                    LoadMusicAsync(musPath, rule.Volume);
                }
                else
                {
                    Plugin.LogError("[AsterVisit] 任务音乐文件/bundle 不存在: " + musPath);
                }
            }
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] ApplyTaskMedia 异常: " + e);
        }
    }

    private void RevertTaskMedia(string why, bool backToBgm = true)
    {
        if (_activeRule == null) return;
        _activeRule = null;
        UnsubscribeLineSteps();
        try
        {
            StopMusic();
            // v2.8.2：对话切走时切回默认 BGM；离开访问（backToBgm=false）则保持静音
            if (backToBgm) StartBgm("规则还原(" + why + ")");
            if (_raw != null)
            {
                if (_usesVideo && _vp != null)
                {
                    if (_videoPausedForTask)
                    {
                        try { _vp.Play(); } catch { }
                        _videoPausedForTask = false;
                    }
                    _raw.texture = _rt;
                }
                else if (_imgTex != null)
                {
                    _raw.texture = _imgTex;
                    _raw.color = Color.white;
                }
            }
            DestroyStepTexture();
            if (_taskTex != null)
            {
                UnityEngine.Object.Destroy(_taskTex);
                _taskTex = null;
            }
            Plugin.LogInfo("[AsterVisit] 任务媒体还原(" + why + "): 默认背景、音乐停止");
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] RevertTaskMedia 异常: " + e);
        }
    }

    private void StopMusic()
    {
        _musicReqSeq++; // 作废在途异步加载回调，避免停歌后旧歌又响起
        _pendingMusicClip = null;
        _pendingMusicVolume = 0f;
        try
        {
            if (_music == null || _music.Equals(null))
            {
                _musicFading = false;
                _musicFadingOut = false;
                return;
            }
            if (!_music.isPlaying)
            {
                _musicFading = false;
                _musicFadingOut = false;
                _music.volume = 0f;
                return;
            }
            if (_musicFading && _musicFadingOut) return; // 淡出中不重置进度
            _musicFadeFrom = Mathf.Clamp01(_music.volume);
            _musicFadeTo = 0f;
            _musicFadeElapsed = 0f;
            _musicFadingOut = true;
            _musicFading = true;
        }
        catch
        {
            _musicFading = false;
            _musicFadingOut = false;
        }
    }

    private void EnsureMusic()
    {
        try
        {
            if (_music == null || _music.Equals(null))
            {
                _music = gameObject.AddComponent<AudioSource>();
                _music.playOnAwake = false;
                _music.loop = true;
            }
        }
        catch (Exception e) { Plugin.LogError("[AsterVisit] EnsureMusic 异常: " + e); }
    }

    // 切到目标曲：无歌在播直接淡入；同曲在播平滑回目标音量；异曲在播先淡出旧曲，完成后换 clip 淡入
    private void PlayMusicWithFade(AudioClip clip, float targetVolume)
    {
        if (_music == null || _music.Equals(null) || clip == null || clip.Equals(null)) return;
        targetVolume = Mathf.Clamp01(targetVolume);
        try
        {
            bool playing = _music.isPlaying;
            AudioClip current = _music.clip;
            bool sameClip = current != null && !current.Equals(null) && ReferenceEquals(current, clip);

            if (!playing)
            {
                _musicFading = false;
                _musicFadingOut = false;
                _pendingMusicClip = null;
                PlayClipWithFadeIn(clip, targetVolume);
                return;
            }
            if (sameClip)
            {
                _pendingMusicClip = null;
                float cur = Mathf.Clamp01(_music.volume);
                if (!_musicFading && Mathf.Abs(cur - targetVolume) < 0.001f) return;
                if (_musicFading && !_musicFadingOut && Mathf.Abs(_musicFadeTo - targetVolume) < 0.001f) return;
                _musicFadeFrom = cur;
                _musicFadeTo = targetVolume;
                _musicFadeElapsed = 0f;
                _musicFadingOut = false;
                _musicFading = true;
                return;
            }
            _pendingMusicClip = clip;
            _pendingMusicVolume = targetVolume;
            if (_musicFading && _musicFadingOut) return;
            _musicFadeFrom = Mathf.Clamp01(_music.volume);
            _musicFadeTo = 0f;
            _musicFadeElapsed = 0f;
            _musicFadingOut = true;
            _musicFading = true;
        }
        catch (Exception e) { Plugin.LogError("[AsterVisit] PlayMusicWithFade 异常: " + e); }
    }

    private void PlayClipWithFadeIn(AudioClip clip, float targetVolume)
    {
        if (_music == null || _music.Equals(null) || clip == null || clip.Equals(null)) return;
        try
        {
            AudioClip old = _music.clip;
            if (old != null && !old.Equals(null) && !ReferenceEquals(old, clip)
                && !ReferenceEquals(old, _bgmClip) && !AudioBundleLoader.IsManagedClip(old))
                UnityEngine.Object.Destroy(old);
            _music.clip = clip;
            _music.loop = true;
            targetVolume = Mathf.Clamp01(targetVolume);
            _music.volume = 0f;
            _music.Play();
            _musicFadeFrom = 0f;
            _musicFadeTo = targetVolume;
            _musicFadeElapsed = 0f;
            _musicFadingOut = false;
            _musicFading = MusicFadeSeconds > 0f;
            if (!_musicFading) _music.volume = targetVolume;
        }
        catch (Exception e) { Plugin.LogError("[AsterVisit] PlayClipWithFadeIn 异常: " + e); }
    }

    private void TickMusicFade()
    {
        if (!_musicFading) return;
        try
        {
            if (_music == null || _music.Equals(null))
            {
                _musicFading = false;
                _musicFadingOut = false;
                _pendingMusicClip = null;
                return;
            }
            _musicFadeElapsed += Mathf.Max(0f, Time.unscaledDeltaTime);
            float k = MusicFadeSeconds <= 0f ? 1f : Mathf.Clamp01(_musicFadeElapsed / MusicFadeSeconds);
            _music.volume = Mathf.Lerp(_musicFadeFrom, _musicFadeTo, k);
            if (k < 1f) return;
            bool wasOut = _musicFadingOut;
            _musicFading = false;
            _musicFadingOut = false;
            if (!wasOut)
            {
                _music.volume = _musicFadeTo;
                return;
            }
            try { _music.Stop(); } catch { }
            _music.volume = 0f;
            AudioClip next = _pendingMusicClip;
            float nextVol = _pendingMusicVolume;
            _pendingMusicClip = null;
            _pendingMusicVolume = 0f;
            if (next != null && !next.Equals(null)) PlayClipWithFadeIn(next, nextVol);
        }
        catch (Exception e)
        {
            _musicFading = false;
            _musicFadingOut = false;
            _pendingMusicClip = null;
            Plugin.LogError("[AsterVisit] TickMusicFade 异常: " + e);
        }
    }

    // v4.3.0：任务音乐改走托管后台解码管线（NVorbis/NLayer/RIFF，Task.Run 解码 + Pump 收割）。
    // 旧 UnityWebRequestMultimedia 音频链路在 13.5 上不可用（icall 未注册，astervisit.log 26 例
    // DownloadHandlerAudioClip::Create 失败实锤），已删除。
    private void LoadMusicAsync(string path, int volume)
    {
        try
        {
            Plugin.LogInfo("[AsterVisit] 加载任务音乐: " + Path.GetFileName(path));
            int req = ++_musicReqSeq;
            AudioClipLoader.Begin(path, "[AsterVisit]", clip =>
            {
                if (clip == null || clip.Equals(null)) return;
                // 加载期间已停歌/还原/退出/切了别的歌则丢弃
                if (req != _musicReqSeq || _activeRule == null || _music == null || _music.Equals(null))
                {
                    if (!AudioBundleLoader.IsManagedClip(clip))
                        try { UnityEngine.Object.Destroy(clip); } catch { }
                    return;
                }
                try
                {
                    PlayMusicWithFade(clip, Mathf.Clamp01(volume / 100f));
                    Plugin.LogInfo("[AsterVisit] 任务音乐播放中: " + Path.GetFileName(path) + "  音量=" + volume);
                }
                catch (Exception e)
                {
                    Plugin.LogError("[AsterVisit] 任务音乐播放异常: " + e);
                }
            });
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] 任务音乐加载异常: " + e);
        }
    }

    // ============================================================
    //  v2.8.2 默认访问 BGM：进入访问即循环播放 Cfg.BgmFile（media\aster 目录）。
    //  规则音乐命中时让位（ApplyTaskMedia 的 StopMusic），对话切走由
    //  RevertTaskMedia 调 StartBgm 切回；离开访问由 OnNarrateEnding 停止。
    //  v4.3.0：托管后台解码 + keeper 锚定，跨访问复用，第二次进访问零音频加载。
    // ============================================================
    private void StartBgm(string reason)
    {
        try
        {
            if (_music == null || _music.Equals(null) || !_bgDeployed) return;
            if (_activeRule != null) return;                    // 规则音乐期间不打断
            if (string.IsNullOrEmpty(Cfg.BgmFile)) return;      // 配置留空 = 不播放
            string p = Path.Combine(Path.Combine(PluginDir, Cfg.MediaDir), Cfg.BgmFile);

            // clip 已缓存、对应同一文件且有效 → 直接播放
            if (_bgmClip != null && !_bgmClip.Equals(null) && _bgmPath == p && ClipAlive(_bgmClip))
            {
                TryPlayBgm(reason);
                return;
            }
            if (_bgmClip != null && !_bgmClip.Equals(null))
            {
                Plugin.LogInfo("[AsterVisit] 缓存 BGM clip 已失效（被场景卸载回收），丢弃后重新加载");
                _bgmClip = null;
            }

            // clip 为空/失效或切换了文件：在途请求期间跳过，避免重复发起
            if (_bgmLoading) return;
            _bgmClip = null;
            // v4.7.5：Resolve 只认 manifest 登记的 clipName（v4.3.0 的扩展名自动回退已随"只认 clipName"规范删除）
            string rp = AudioClipLoader.Resolve(p);
            if (rp == null)
            {
                // 不锁死：玩家可能中途把 bundle 放进去，每次访问重新探测。
                Plugin.LogError("[AsterVisit] 默认背景音乐对应的 AudioBundle 不存在(本次跳过，下次访问会再探测): " + p);
                return;
            }
            p = rp;
            _bgmLoading = true;
            Plugin.LogInfo("[AsterVisit] 开始异步加载默认背景音乐(AudioBundle): " + Cfg.BgmFile);
            LoadBgmAsync(p);
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] StartBgm 异常: " + e);
        }
    }

    // 实际起播（含安全条件）。加载回调与 ShowDialogScreen 都走这里。
    private void TryPlayBgm(string reason)
    {
        if (_music == null || _music.Equals(null) || !_bgDeployed || _exiting || _activeRule != null) return;
        if (_bgmClip == null || _bgmClip.Equals(null) || !ClipAlive(_bgmClip)) return;
        if (!_dialogScreenShown) return;   // 还在加载阶段，等 ShowDialogScreen 触发再播
        try
        {
            bool same = _music.clip != null && !_music.clip.Equals(null) && ReferenceEquals(_music.clip, _bgmClip);
            bool playing = _music.isPlaying;
            float target = Mathf.Clamp01(Cfg.MusicVolume / 100f);
            PlayMusicWithFade(_bgmClip, target);
            if (!same)
                Plugin.LogInfo("[AsterVisit] 默认背景音乐播放(" + reason + "): " + Cfg.BgmFile
                    + " 时长=" + _bgmClip.length.ToString("0.0") + "s 音量=" + Cfg.MusicVolume);
            else if (!playing)
                Plugin.LogInfo("[AsterVisit] 默认背景音乐继续(" + reason + ")");
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] TryPlayBgm 异常: " + e);
        }
    }

    // v4.3.0：BGM 改走托管后台解码管线。加载完成即绑定 keeper（防 UnloadUnusedAssets 回收），
    // 若已进入访问界面直接播；clip 跨访问缓存，第二次进访问零音频加载。
    private void LoadBgmAsync(string path)
    {
        try
        {
            AudioClipLoader.Begin(path, "[AsterVisit]", clip =>
            {
                _bgmLoading = false;
                if (clip == null || clip.Equals(null))
                {
                    _bgmClip = null;
                    return;
                }
                // BGM 是跨访问通用资源，无论状态如何都缓存，绝不丢已解码的 clip。
                _bgmClip = clip;
                _bgmPath = path;
                TryBindBgmClip(clip);
                if (_bgDeployed && !_exiting && _music != null && !_music.Equals(null)
                    && _activeRule == null && _dialogScreenShown)
                {
                    TryPlayBgm("BGM加载完成");
                }
            });
        }
        catch (Exception e)
        {
            // 解码发起失败也要复位，否则 _bgmLoading 永久 true 再也无法加载
            _bgmLoading = false;
            Plugin.LogError("[AsterVisit] LoadBgmAsync 异常(已复位在途标志): " + e);
        }
    }

    // 常驻 keeper AudioSource（挂在 DontDestroyOnLoad 的 Director gameObject 上）：
    // _music.clip 会被任务节点音乐临时顶掉，BGM 必须另有 native 引用锚，否则
    // 场景 UnloadUnusedAssets 会把它当无引用资源回收，下次访问被迫重新解码。
    private void EnsureKeeper()
    {
        try
        {
            if (_keeper == null || _keeper.Equals(null))
            {
                _keeper = gameObject.AddComponent<AudioSource>();
                _keeper.playOnAwake = false;
                _keeper.loop = false;
                _keeper.mute = true;      // 只做 clip 引用锚，永不发声
                _keeper.volume = 0f;
            }
        }
        catch (Exception e) { Plugin.LogError("[AsterVisit] EnsureKeeper 异常: " + e); }
    }

    private void TryBindBgmClip(AudioClip clip)
    {
        try
        {
            if (_keeper == null || _keeper.Equals(null)) return;
            if (_keeper.clip == null || _keeper.clip.Equals(null) || !ReferenceEquals(_keeper.clip, clip))
                _keeper.clip = clip;   // 一次解码终身复用
        }
        catch { }
    }

    // 缓存的 AudioClip 可能被场景 UnloadUnusedAssets 回收：托管包装仍非 null（Equals(null) 为 false），
    // 但 native 已释放，绑上去 Play 无声。这里创建的是 AudioClip.Create 回调喂 PCM 的 clip，
    // 其 loadState 不一定回读为 Loaded，故只做非空 + 时长判活（与 LeafVisit 侧一致）。
    private static bool ClipAlive(AudioClip clip)
    {
        try
        {
            if (clip == null || clip.Equals(null)) return false;
            return clip.length > 0f;
        }
        catch { return false; }
    }

    // ============================================================
    //  媒体背景：ScreenSpaceOverlay Canvas，sortingOrder=-500
    //  —— 在所有 3D 之上、对话 UI(Overlay sortingOrder>=0) 之下
    // ============================================================
    private void DeployBackground()
    {
        try
        {
            _media = new MediaLoader(Path.Combine(PluginDir, Cfg.MediaDir));
            _media.Scan();
            Plugin.LogInfo("[AsterVisit] 媒体目录扫描: 图片 " + _media.Images.Count + " 个, 视频 " + _media.Videos.Count + " 个");

            _bgGo = new GameObject("AsterVisitBg");
            UnityEngine.Object.DontDestroyOnLoad(_bgGo);
            try { _bgGo.transform.SetParent(transform, false); } catch { }

            var canvas = _bgGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = -500;

            var scaler = _bgGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;

            var imgGo = new GameObject("AsterBgImage");
            imgGo.transform.SetParent(_bgGo.transform, false);
            _raw = imgGo.AddComponent<RawImage>();
            _raw.raycastTarget = false;  // 不拦截鼠标，保证对话 UI 可点
            var rt = _raw.rectTransform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            // 任务音乐源：挂常驻 Director host（不随 _bgGo 销毁），退出淡出可跨背景清理完整播完
            EnsureMusic();

            // v4.3.0：BGM keeper 常驻锚（挂 Director 上，不随背景销毁），一次解码终身复用
            EnsureKeeper();

            bool hasMedia = false;

            // 视频优先：RenderTexture 方案——VideoPlayer 渲染进 RT，RawImage 只赋一次，
            // 不再每帧轮询 texture。
            if (_media.Videos.Count > 0)
            {
                string video = _media.Videos[0];
                _usesVideo = true;
                _rt = new RenderTexture(1920, 1080, 0, RenderTextureFormat.ARGB32);
                _rt.Create();
                _vp = MediaLoader.SetupVideoPlayer(_bgGo, video, Cfg.VideoVolume, _rt);
                if (_vp != null)
                {
                    _raw.texture = _rt; // 一次性赋值
                    hasMedia = true;
                }
                ColorUtility.TryParseHtmlString(Cfg.BackgroundColor, out Color c);
                _raw.color = c;
                Plugin.LogInfo("[AsterVisit] 使用视频背景: " + Path.GetFileName(video));
            }
            else if (_media.Images.Count > 0)
            {
                string img = _media.Images[0];
                _imgTex = MediaLoader.LoadImageTexture(img);
                if (_imgTex != null)
                {
                    _raw.texture = _imgTex;
                    _raw.color = Color.white;
                    hasMedia = true;
                    Plugin.LogInfo("[AsterVisit] 使用图片背景: " + Path.GetFileName(img));
                }
            }

            if (!hasMedia)
            {
                ColorUtility.TryParseHtmlString(Cfg.BackgroundColor, out Color bg);
                _raw.color = bg;
                Plugin.LogInfo("[AsterVisit] 无媒体，使用纯色背景: " + Cfg.BackgroundColor);
            }

            _bgDeployed = true;
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] 部署背景失败: " + e);
            _bgDeployed = true; // 避免反复重试
        }
    }

    private void DestroyBackground()
    {
        try
        {
            // v2.8.1：任务媒体一并清理
            try { _activeRule = null; StopMusic(); UnsubscribeLineSteps(); } catch { }
            // _music 已改挂常驻 Director host，不随 _bgGo 销毁
            DestroyStepTexture();
            if (_taskTex != null)
            {
                UnityEngine.Object.Destroy(_taskTex);
                _taskTex = null;
            }
            _videoPausedForTask = false;

            if (_vp != null)
            {
                try { _vp.Stop(); } catch { }
                _vp = null;
            }
            if (_rt != null)
            {
                try { _rt.Release(); } catch { }
                UnityEngine.Object.Destroy(_rt);
                _rt = null;
            }
            if (_bgGo != null)
            {
                UnityEngine.Object.Destroy(_bgGo);
                _bgGo = null;
            }
            if (_imgTex != null)
            {
                UnityEngine.Object.Destroy(_imgTex);
                _imgTex = null;
            }
            _raw = null;
            _usesVideo = false;
            _media = null;
            _bgDeployed = false;
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] DestroyBackground 异常: " + e);
        }
    }

    // 退出前还原被禁用的壳 NPC 渲染器
    private void RestoreShell()
    {
        foreach (var r in _hiddenRenderers)
        {
            try
            {
                if (r != null) r.enabled = true;
            }
            catch { }
        }
        _hiddenRenderers.Clear();
    }

    // 退出保持到期：一次性还原模型并销毁背景（此后无任何后台工作）
    private void FinishExit()
    {
        try
        {
            RestoreShell();
            DestroyBackground();
            _exiting = false;
            _exitFallbackArmed = false;
            _inviteIntentUntil = 0f;
            _buttonIntentUntil = 0f;
            _lastInviteTraderId = "";
            VisitShared.VisitArbiter.Release("AsterVisit"); // v4.4.0：兜底清场也释放（幂等）
            Plugin.LogInfo("[AsterVisit] 退出保持结束，已清理背景与壳模型");
        }
        catch (Exception e)
        {
            Plugin.LogError("[AsterVisit] FinishExit 异常: " + e);
        }
    }

    // 加载界面关闭：事件驱动清理入口
    public void OnLoadingScreenClosed()
    {
        if (_exiting)
        {
            Plugin.LogInfo("[AsterVisit] 退出加载界面已关闭（场景切换完成），清理背景与壳模型");
            FinishExit();
        }
        else
        {
            // 进入那次加载屏关闭：正常进入访问，保持背景（仅记录，不清理）
            Plugin.LogInfo("[AsterVisit] 进入加载屏关闭（跳过，背景保持）");
        }
    }

    // v4.1.0：一次性兜底——仅在退出保持期内检查；Close 正常触发会解除武装，
    // 若 Close 丢失（虚分发异常/强制退出），超过宽限窗口则直接 FinishExit，保证背景/按钮一定复位。
    // 固定 30s：远大于正常场景加载（通常 <10s），避免慢加载时误触发；同时保证退出一定能收尾。
    private void Update()
    {
        AudioClipLoader.Pump(); // v4.3.0：托管后台解码管线的每帧收割（主线程回调）
        TickMusicFade();
        if (!_exitFallbackArmed || !_exiting) return;
        if (Time.unscaledTime - _exitFallbackAt > 30.0f)
        {
            Plugin.LogInfo("[AsterVisit] 退出加载屏 Close 未触发（30s 兜底），直接清理背景与壳模型");
            FinishExit();
        }
    }
}
