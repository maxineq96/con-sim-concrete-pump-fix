using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace FixConcretePumps;

[BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
public class Plugin : BasePlugin
{
    internal static new ManualLogSource Log;

    public override void Load()
    {
        Log = base.Log;
        Settings.Bind(Config);

        var harmony = new Harmony(MyPluginInfo.PLUGIN_GUID);
        harmony.PatchAll(typeof(BoomLock));
        harmony.PatchAll(typeof(HoseClearance));

        Log.LogInfo($"{MyPluginInfo.PLUGIN_NAME} {MyPluginInfo.PLUGIN_VERSION} loaded " +
                    $"(arm 3 lock: {Settings.LockArm3ToArm2.Value}, arm 5 lock: {Settings.LockArm5ToArm4.Value}, " +
                    $"hose: {Settings.Hose.Value}).");
    }
}
