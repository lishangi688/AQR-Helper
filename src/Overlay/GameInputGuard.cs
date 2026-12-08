using System;
using HarmonyLib;

namespace AQRLiteHelper.Overlay
{
    /// <summary>
    /// While the level picker is open, skips <c>scrController.ProcessKeyInputs</c>
    /// (the same early return the game takes while paused) so clicks and keys aimed
    /// at the picker do not count as hits, e.g. moving the planet in level select.
    /// The game's own async key queue is still drained, so nothing replays afterwards.
    /// </summary>
    internal static class GameInputGuard
    {
        private static Harmony? _harmony;

        /// <summary>Set on the main thread by the picker; read by the game's input loop.</summary>
        public static bool Blocking { get; set; }

        public static void Install(string modId)
        {
            if (_harmony != null)
            {
                return;
            }

            try
            {
                var target = AccessTools.Method(typeof(scrController), "ProcessKeyInputs");
                if (target == null)
                {
                    Main.Mod?.Logger.Warning("未找到 scrController.ProcessKeyInputs，选择窗口打开时无法屏蔽游戏输入。");
                    return;
                }

                var harmony = new Harmony(modId + ".input-guard");
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(GameInputGuard), nameof(Prefix)));
                _harmony = harmony;
            }
            catch (Exception ex)
            {
                Main.Mod?.Logger.Warning($"安装输入屏蔽失败：{ex.Message}");
            }
        }

        public static void Uninstall()
        {
            Blocking = false;
            if (_harmony == null)
            {
                return;
            }

            try
            {
                _harmony.UnpatchAll(_harmony.Id);
            }
            catch (Exception ex)
            {
                Main.Mod?.Logger.Warning($"移除输入屏蔽失败：{ex.Message}");
            }

            _harmony = null;
        }

        private static bool Prefix()
        {
            return !Blocking;
        }
    }
}
