using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace AQRLiteHelper.Overlay
{
    /// <summary>
    /// While the level picker is open, the game ignores keyboard and click input, so
    /// keys aimed at the picker do not also act on the game:
    /// <list type="bullet">
    /// <item><c>scrController.ProcessKeyInputs</c>: hits (the game's own early return while paused).</item>
    /// <item><c>RDInput.GetState</c> / <c>GetMain</c>: menu actions such as Esc opening the pause menu.</item>
    /// <item><c>scnEditor.HandleKeyboardActions</c>: editor shortcuts (Esc, 1, 2, 9, Enter, ...).</item>
    /// </list>
    /// Blocking lasts one extra frame after the picker closes: Unity does not order our
    /// Update against the game's, so the key that closed the picker could otherwise
    /// still reach the game in the same frame.
    /// </summary>
    internal static class GameInputGuard
    {
        private static Harmony? _harmony;
        private static bool _picking;
        private static int _releaseFrame = -1;

        /// <summary>Main thread only, like the game code that reads it.</summary>
        public static bool IsBlocking => _picking || Time.frameCount <= _releaseFrame;

        public static void Block()
        {
            _picking = true;
        }

        public static void Release()
        {
            if (_picking)
            {
                _picking = false;
                _releaseFrame = Time.frameCount + 1;
            }
        }

        public static void Install(string modId)
        {
            if (_harmony != null)
            {
                return;
            }

            var harmony = new Harmony(modId + ".input-guard");
            Patch(harmony, AccessTools.Method(typeof(scrController), "ProcessKeyInputs"), nameof(SkipPrefix));
            Patch(harmony, AccessTools.Method(typeof(RDInput), nameof(RDInput.GetState)), nameof(GetStatePrefix));
            Patch(harmony, AccessTools.Method(typeof(RDInput), nameof(RDInput.GetMain)), nameof(GetMainPrefix));
            Patch(harmony, AccessTools.Method(typeof(scnEditor), "HandleKeyboardActions"), nameof(SkipPrefix));
            _harmony = harmony;
        }

        public static void Uninstall()
        {
            _picking = false;
            _releaseFrame = -1;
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

        private static void Patch(Harmony harmony, MethodInfo? target, string prefixName)
        {
            if (target == null)
            {
                Main.Mod?.Logger.Warning($"未找到要屏蔽的游戏输入方法（{prefixName}），选择窗口打开时该部分输入不会被屏蔽。");
                return;
            }

            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(GameInputGuard), prefixName));
            }
            catch (Exception ex)
            {
                Main.Mod?.Logger.Warning($"屏蔽 {target.DeclaringType?.Name}.{target.Name} 失败：{ex.Message}");
            }
        }

        private static bool SkipPrefix()
        {
            return !IsBlocking;
        }

        private static bool GetStatePrefix(ref bool __result)
        {
            if (!IsBlocking)
            {
                return true;
            }

            __result = false;
            return false;
        }

        private static bool GetMainPrefix(ref int __result)
        {
            if (!IsBlocking)
            {
                return true;
            }

            __result = 0;
            return false;
        }
    }
}
