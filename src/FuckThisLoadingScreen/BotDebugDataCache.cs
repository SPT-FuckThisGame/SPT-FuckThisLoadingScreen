using System;
using System.IO;
using System.Reflection;
using HarmonyLib;

namespace FuckThisLoadingScreen
{
    /// <summary>
    /// <c>DebugBotData.Instance</c> is <c>_instance ?? (_instance = Load())</c>, and <c>Load</c> returns null when the developer file
    /// <c>DebugBotData.txt</c> is absent, so every bot hostility check (<c>BotSettings.IgnoreBackendHostility</c>) runs a
    /// <c>File.Exists</c>: 1-3 ms per bot spawn and more from <c>BotSettings.IsPlayerWarn</c>. This prefix checks the file once per
    /// process and skips <c>Load</c> while it is absent; the skipped original returns null, exactly as the native method does.
    /// </summary>
    internal static class BotDebugDataCache
    {
        /// <summary>The relative path the native <c>Load</c> checks (game working directory).</summary>
        internal const string FileName = "DebugBotData.txt";

        internal static Func<bool> Enabled;
        internal static Func<string, bool> Exists = File.Exists;
        /// <summary>Cached file state: 0 unknown, 1 absent, 2 present.</summary>
        private static int _state;

        internal static void Install(Harmony harmony, Func<string, Type> find, Guid module)
        {
            Type data = find("DebugBotData");
            if (data.Module.ModuleVersionId != module)
                throw new NotSupportedException("Unsupported bot debug data module");
            MethodInfo load = AccessTools.DeclaredMethod(data, "Load", Type.EmptyTypes);
            if (load == null || !load.IsStatic || load.ReturnType != data)
                throw new MissingMethodException("static DebugBotData DebugBotData.Load() ABI");
            harmony.Patch(load, prefix: new HarmonyMethod(typeof(BotDebugDataCache), nameof(LoadPrefix)) { priority = Priority.Last });
        }

        /// <summary>Forgets the cached file state (plugin cleanup and fixtures).</summary>
        internal static void Reset()
        {
            Enabled = null;
            Exists = File.Exists;
            _state = 0;
        }

        /// <summary>Skipping prefix: replaces the native null result for an absent file without touching the file system again.</summary>
        internal static bool LoadPrefix(bool __runOriginal)
        {
            if (!__runOriginal)
                return false;
            if (Enabled == null || !Enabled())
                return true;
            if (_state == 0)
                _state = Exists(FileName) ? 2 : 1;
            return _state == 2;
        }
    }
}
