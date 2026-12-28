using System;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace AsterPouch;

[BepInPlugin("com.aster.pouch", "Aster Pouch", "1.0.1")]
public class AsterPouchPlugin : BasePlugin
{
    public static ManualLogSource LogSrc;
    public static int _lastAffected = -1;

    public override void Load()
    {
        LogSrc = Log;
        LogInfo("[小包] Aster Pouch v1.6.0 已加载");

        var harmony = new Harmony("com.aster.pouch");
        harmony.PatchAll();

        AsterPouchPatches.ExtendSlotArrays();
    }

    public static void LogInfo(string msg) => LogSrc?.LogInfo(msg);
    public static void LogError(string msg) => LogSrc?.LogError(msg);
}