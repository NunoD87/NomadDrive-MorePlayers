using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace NomadDriveMorePlayers
{
    /// <summary>
    /// Read-only diagnostics: logs what party size the game feeds into its loot economy and how strongly
    /// it scales. Found in the code: WorldGenerator.InitializeSeedManager sets
    /// WorldSettings.PartySize = Clamp(lobby PendingMaxPlayers, 1, 8). This changes nothing.
    /// </summary>
    internal static class EconomyDiagnostics
    {
        internal static void Patch(Harmony harmony, Assembly asm)
        {
            SeedDiagnostics.PatchGame(harmony, asm);

            // Patching WorldGenerator.InitializeSeedManager (even with only a postfix) makes Harmony re-emit its IL, and the
            // copy loses the jump out of its foreach/try-finally: a saved world's seed is then overwritten by a random one.
            // The default path therefore leaves that method alone (see SeedDiagnostics.SetPackedPrefix).
            if (!Plugin.UseClampTranspiler.Value) { Plugin.Log.LogInfo("Economy: InitializeSeedManager left unpatched (party size is raised via the packed settings)."); return; }

            var gen = asm.GetType("NomadDrive.Features.WorldGeneration.WorldGenerator");
            if (gen == null) { Plugin.Log.LogWarning("Economy log: WorldGenerator not found."); return; }
            var m = AccessTools.Method(gen, "InitializeSeedManager");
            if (m == null) { Plugin.Log.LogWarning("Economy log: InitializeSeedManager not found."); return; }
            HarmonyMethod trans = !Plugin.DisableEconomyPatches.Value && Plugin.EconomyPartyMax.Value > 8
                ? new HarmonyMethod(typeof(EconomyDiagnostics), nameof(RaiseWorldGenClamp)) : null;
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(EconomyDiagnostics), nameof(After)), transpiler: trans);
            Plugin.Log.LogWarning("Economy: LEGACY transpiler on InitializeSeedManager is ON (UseClampTranspiler). Known to overwrite saved seeds.");
        }

        // Game default: Clamp(PendingMaxPlayers, 1, 8) when the world is created. Swap the 8 for our limit.
        private static IEnumerable<CodeInstruction> RaiseWorldGenClamp(IEnumerable<CodeInstruction> code)
        {
            var list = code.ToList();
            int hits = 0;
            for (int i = 1; i < list.Count - 1; i++)
            {
                if (list[i].opcode == OpCodes.Ldc_I4_8 && list[i - 1].opcode == OpCodes.Ldc_I4_1 &&
                    list[i + 1].operand is MethodInfo mi && mi.Name == "Clamp")
                {
                    list[i] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(EconomyDiagnostics), nameof(PartyMax)));
                    hits++;
                }
            }
            Plugin.Log.LogInfo("Economy patch: world-creation party clamp replaced at " + hits + " place(s).");
            return list;
        }

        internal static int PartyMax() { return Plugin.EconomyPartyMax.Value; }

        // EvilCore.WorldEconomySettings.ClampPartySize: game clamps to 1..8 (also when settings are unpacked).
        internal static void PatchSettings(Harmony harmony, Assembly asm)
        {
            var t = asm.GetType("EvilCore.WorldEconomySettings");
            var m = t == null ? null : AccessTools.Method(t, "ClampPartySize");
            if (m == null) { Plugin.Log.LogWarning("Economy patch: WorldEconomySettings.ClampPartySize not found."); return; }
            if (Plugin.DisableEconomyPatches.Value) { Plugin.Log.LogInfo("Economy patch: DISABLED in config (DisableEconomyPatches)."); return; }
            if (Plugin.EconomyPartyMax.Value <= 8) { Plugin.Log.LogInfo("Economy patch: party clamp left at the game's 8."); return; }
            harmony.Patch(m, prefix: new HarmonyMethod(typeof(EconomyDiagnostics), nameof(ClampPrefix)));
            Plugin.Log.LogInfo("Economy patch: ClampPartySize now allows up to " + Plugin.EconomyPartyMax.Value + ".");
        }

        // The game's signature is static byte ClampPartySize(byte value).
        private static bool ClampPrefix(ref byte __result, byte __0)
        {
            __result = (byte)Math.Max(1, Math.Min(Plugin.EconomyPartyMax.Value, (int)__0));
            return false;
        }

        private static void After(object __instance)
        {
            try
            {
                var t = __instance.GetType();
                bool server = false;
                var isServer = AccessTools.Property(t, "isServer");
                if (isServer != null) server = (bool)isServer.GetValue(__instance, null);

                var ws = AccessTools.Property(t, "WorldSettings")?.GetValue(__instance, null);
                Plugin.Log.LogInfo("Economy log (" + (server ? "host" : "client") + "): WorldSettings = " + Dump(ws));

                LogAssumptions();
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Economy log failed: " + e.Message);
            }
        }

        internal static string Dump(object o)
        {
            if (o == null) return "null";
            var type = o.GetType();
            var parts = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(f => f.Name.IndexOf("Password", StringComparison.OrdinalIgnoreCase) < 0)
                .Select(f => f.Name + "=" + f.GetValue(o))
                .Concat(type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.GetIndexParameters().Length == 0 && p.CanRead)
                    .Select(p => { try { return p.Name + "=" + p.GetValue(o, null); } catch { return p.Name + "=?"; } }));
            return type.Name + " { " + string.Join(", ", parts.ToArray()) + " }";
        }

        private static bool _assumptionsLogged;

        private static void LogAssumptions()
        {
            if (_assumptionsLogged) return;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type cfg;
                try { cfg = asm.GetType("NomadDrive.Features.WorldGeneration.ObjectSpawning.Economy.EconomyAssumptionsConfig"); }
                catch { continue; }
                if (cfg == null) continue;
                var objs = Resources.FindObjectsOfTypeAll(cfg);
                if (objs == null || objs.Length == 0) { Plugin.Log.LogInfo("Economy log: no EconomyAssumptionsConfig loaded yet."); return; }
                foreach (var o in objs)
                    Plugin.Log.LogInfo("Economy log: " + o.name + " " + Dump(o));
                _assumptionsLogged = true;
                return;
            }
        }
    }
}
