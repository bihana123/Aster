using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using EFT;
using EFT.InventoryLogic;
using EFT.Trading;
using EFT.UI;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AsterSupply;

/// <summary>
/// v3.6.0：寄卖商品「右键下架」。
///
/// 挂点（已验证）：补丁 ItemUiContext.GetItemContextInteractions 后补，往 ContextInteractions 的
/// _dynamicInteractions 塞一条「下架商品」DynamicContextInteraction；只有 Aster 商人、物品 Id 以 65b 开头才加。
///
/// 后端链路（v3.6.0 重写，照搬工作区 tushonka_common 的 SPT 标准做法）：
///   地址与 session 不从游戏内部 session 对象取（那个单例在本版本拿不到），而是直接读启动命令行：
///     - 含 "BackendUrl" 的 -config=JSON 参数 → BackendUrl（本地 http://127.0.0.1:port）
///     - -token= 参数 → session id（= PHPSESSID）
///   用 System.Net.Http.HttpClient 在线程池发 POST {backend}/aster-supply/remove/{entryId}，
///   header: Cookie: PHPSESSID=&lt;token&gt;。成功后回主线程 RefreshAssortment。
/// </summary>
[BepInPlugin("com.aster.supply", "Aster Supply", "1.0.0")]
public class AsterSupplyPlugin : BasePlugin
{
    public static BepInEx.Logging.ManualLogSource LogSrc;

    public AsterSupplyPlugin()
    {
        LogSrc = Log;
    }

    public override void Load()
    {
        var harmony = new Harmony("com.aster.supply");
        int hooks = 0, missed = 0;

        void Patch(string label, MethodBase target, HarmonyMethod postfix)
        {
            if (target == null)
            {
                LogError("[Supply] hook MISS: " + label);
                missed++;
                return;
            }
            try
            {
                harmony.Patch(target, postfix: postfix);
                hooks++;
                LogInfo("[Supply] hook OK: " + label);
            }
            catch (Exception e)
            {
                missed++;
                LogError("[Supply] hook FAIL: " + label + " -> " + e.Message);
            }
        }

        Patch("TraderDealScreen.Show", AccessTools.Method(typeof(TraderDealScreen), "Show"),
            new HarmonyMethod(typeof(SupplyContextHook), nameof(SupplyContextHook.ShowPostfix)));

        Patch("ItemUiContext.GetItemContextInteractions", AccessTools.Method(typeof(ItemUiContext), "GetItemContextInteractions"),
            new HarmonyMethod(typeof(SupplyContextHook), nameof(SupplyContextHook.ItemContextPostfix)));

        LogInfo("[Supply] Aster Supply v3.6.0 loaded, hooks=" + hooks + " missed=" + missed);
        var (url, token) = SupplyRequester.ResolveBackend();
        LogInfo("[Supply] backend=" + (url ?? "NULL") + " | token=" + (token != null ? "set(" + token.Length + ")" : "NULL"));
    }

    public static void LogInfo(string msg) => LogSrc?.LogInfo(msg);
    public static void LogError(string msg) => LogSrc?.LogError(msg);
}

public static class SupplyContextHook
{
    public const string AsterTraderId = "65a0000000000000000000a2";
    private const string SupplyIdPrefix = "65b";
    private const string DynKey = "aster_unshelf";

    private static Trader _currentTrader;

    public static void ShowPostfix(TraderDealScreen __instance, Trader trader)
    {
        _currentTrader = trader;
    }

    public static void ItemContextPostfix(ContextInteractions<EItemInfoButton> __result, ItemContext itemContext)
    {
        try
        {
            if (__result == null || itemContext == null)
            {
                return;
            }
            // 在主线程上下文里确保刷新宿主已建好（不能从后台线程建 GameObject）
            DrainHost.Ensure();
            if (_currentTrader == null ||
                !string.Equals(_currentTrader.Id, AsterTraderId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Item item = itemContext.Item;
            if (item == null)
            {
                return;
            }

            string itemId = item.Id?.ToString() ?? "";
            if (!itemId.StartsWith(SupplyIdPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (__result._dynamicInteractions.ContainsKey(DynKey))
            {
                return;
            }

            string entryId = itemId;
            __result._dynamicInteractions[DynKey] = new DynamicContextInteraction(
                DynKey,
                "下架商品",
                (System.Action)delegate
                {
                    AsterSupplyPlugin.LogInfo("[Supply] >>> 按钮被点击 -> " + entryId);
                    SupplyRequester.SendRemove(entryId);
                },
                (Sprite)null,
                null,
                null);
            AsterSupplyPlugin.LogInfo("[Supply] unshelf button attached -> " + entryId);
        }
        catch (Exception e)
        {
            AsterSupplyPlugin.LogError("[Supply] item context postfix failed: " + e);
        }
    }

    public static void OnRemoveResult(string entryId, bool ok)
    {
        if (ok)
        {
            // 必须在 Unity 主线程刷新货架
            SupplyMainThread.RunOnMain(() =>
            {
                try
                {
                    _currentTrader?.RefreshAssortment(true, true);
                    AsterSupplyPlugin.LogInfo("[Supply] assortment refresh fired after " + entryId);
                }
                catch (Exception e)
                {
                    AsterSupplyPlugin.LogInfo("[Supply] refresh failed: " + e.Message);
                }
            });
        }
        else
        {
            AsterSupplyPlugin.LogError("[Supply] remove rejected: " + entryId);
        }
    }
}

public static class SupplyRequester
{
    private static readonly HttpClient _http = new HttpClient(new HttpClientHandler
    {
        UseCookies = false,
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    public static (string url, string token) ResolveBackend()
    {
        string host = null, token = null;
        try
        {
            foreach (string arg in Environment.GetCommandLineArgs())
            {
                if (arg.Contains("BackendUrl"))
                {
                    string json = arg.Replace("-config=", string.Empty).Replace('\'', '"');
                    var cfg = JsonSerializer.Deserialize<LaunchConfig>(json);
                    host = cfg?.BackendUrl;
                }
                if (arg.StartsWith("-token=", StringComparison.Ordinal))
                {
                    token = arg.Substring("-token=".Length);
                }
            }
        }
        catch (Exception e)
        {
            AsterSupplyPlugin.LogError("[Supply] ResolveBackend parse failed: " + e.Message);
        }
        return (host, token);
    }

    public static void SendRemove(string entryId)
    {
        Task.Run(async () =>
        {
            try
            {
                var (baseUrl, token) = ResolveBackend();
                AsterSupplyPlugin.LogInfo("[Supply] POST remove " + entryId + " -> " + baseUrl + " | tokenLen=" + (token?.Length ?? 0));
                if (string.IsNullOrEmpty(baseUrl))
                {
                    AsterSupplyPlugin.LogError("[Supply] 拿不到后端地址，放弃");
                    return;
                }

                string url = baseUrl.TrimEnd('/') + "/aster-supply/remove/" + entryId;
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Add("Cookie", "PHPSESSID=" + (token ?? ""));
                req.Headers.Add("requestcompressed", "0");
                req.Headers.Add("responsecompressed", "0");
                req.Content = new ByteArrayContent(Array.Empty<byte>());

                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                AsterSupplyPlugin.LogInfo("[Supply] " + url + " -> " + (int)resp.StatusCode + " | body=" + body);

                bool ok = resp.IsSuccessStatusCode && body != null && body.Contains("\"ok\":true");
                SupplyContextHook.OnRemoveResult(entryId, ok);
            }
            catch (Exception e)
            {
                AsterSupplyPlugin.LogError("[Supply] SendRemove http failed: " + e);
            }
        });
    }

    private class LaunchConfig
    {
        [JsonPropertyName("BackendUrl")]
        public string BackendUrl { get; set; }
    }
}

/// <summary>把回主线程的 action 排到一个常驻 MonoBehaviour 的 Update 里执行。</summary>
public static class SupplyMainThread
{
    private static readonly ConcurrentQueue<Action> _queue = new ConcurrentQueue<Action>();

    public static void RunOnMain(Action a)
    {
        _queue.Enqueue(a);
        // 宿主在 ItemContextPostfix（主线程）里已 Ensure，这里只排队
    }

    public static void Drain()
    {
        while (_queue.TryDequeue(out var a))
        {
            try { a(); } catch (Exception e) { AsterSupplyPlugin.LogError("[Supply] main action failed: " + e.Message); }
        }
    }
}

public class DrainHost : MonoBehaviour
{
    public static void Ensure()
    {
        if (_go != null)
        {
            return;
        }
        ClassInjector.RegisterTypeInIl2Cpp<DrainHost>();
        _go = new GameObject("AsterSupplyMain");
        Object.DontDestroyOnLoad(_go);
        _go.AddComponent<DrainHost>();
        AsterSupplyPlugin.LogInfo("[Supply] main-thread host created");
    }

    private static GameObject _go;

    private void Update()
    {
        SupplyMainThread.Drain();
    }
}
