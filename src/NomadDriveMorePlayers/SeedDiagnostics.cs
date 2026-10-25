using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace NomadDriveMorePlayers
{
    /// <summary>
    /// Read-only. Logs every place the world seed is chosen, so a seed that changes after resuming a save
    /// can be traced: which slot was selected, whether the game saw a loaded world, the saved seed, the lobby's
    /// pending seed, and the seed the world generator ended up with. Changes nothing.
    /// Lines start with "SEED:" so they are easy to grep.
    /// </summary>
    internal static class SeedDiagnostics
    {
        private const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // ---- Assembly-CSharp: GameSaveService + WorldGenerator ---------------------------

        internal static void PatchGame(Harmony h, Assembly asm)
        {
            try
            {
                var svc = asm.GetType("NomadDrive.Features.SaveSystem.GameSaveService");
                var select = svc == null ? null : AccessTools.Method(svc, "SelectSlotForContinue");
                if (select != null)
                    h.Patch(select, postfix: Hm(nameof(SelectSlotPostfix)));
                else Plugin.Log.LogWarning("SEED: GameSaveService.SelectSlotForContinue not found.");

                var host = svc == null ? null : AccessTools.Method(svc, "NotifyHostStarted");
                if (host != null)
                    h.Patch(host, prefix: Hm(nameof(HostStartedPrefix)));

                // NOTE: InitializeSeedManager itself is deliberately NOT patched. It contains a foreach (try/finally);
                // a Harmony-rewritten copy of it falls through into the "random seed" branch after loading the saved seed.
                var gen = asm.GetType("NomadDrive.Features.WorldGeneration.WorldGenerator");
                WorldGen = gen;

                var setter = gen == null ? null : gen.GetProperty("Networkseed", All)?.GetSetMethod(true);
                if (setter != null) h.Patch(setter, prefix: Hm(nameof(SetSeedPrefix)));
                else Plugin.Log.LogWarning("SEED: WorldGenerator.Networkseed setter not found.");

                var packedSetter = gen == null ? null : gen.GetProperty("NetworkpackedWorldSettings", All)?.GetSetMethod(true);
                if (packedSetter != null) h.Patch(packedSetter, prefix: Hm(nameof(SetPackedPrefix)));
                else Plugin.Log.LogWarning("SEED: WorldGenerator.NetworkpackedWorldSettings setter not found.");

                Plugin.Log.LogInfo("SEED: seed diagnostics hooked.");
            }
            catch (Exception e) { Plugin.Log.LogWarning("SEED: hook failed: " + e.Message); }
        }

        // ---- Networking: the options the lobby holds ------------------------------------

        internal static void PatchNetworking(Harmony h, Type lobbyManager)
        {
            try
            {
                var set = AccessTools.Method(lobbyManager, "SetPendingWorldOptions");
                if (set != null) h.Patch(set, prefix: Hm(nameof(SetPendingPrefix)));
                else Plugin.Log.LogWarning("SEED: EOSLobbyManager.SetPendingWorldOptions not found.");
            }
            catch (Exception e) { Plugin.Log.LogWarning("SEED: lobby hook failed: " + e.Message); }
        }

        private static HarmonyMethod Hm(string name)
        {
            return new HarmonyMethod(typeof(SeedDiagnostics).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        }

        // ---- hooks ------------------------------------------------------------------------

        private static void SetPendingPrefix(object[] __args)
        {
            try
            {
                foreach (var a in __args)
                {
                    if (a == null || a.GetType().Name != "LobbyCreateOptions") continue;
                    Plugin.Log.LogInfo("SEED: lobby SetPendingWorldOptions " + EconomyDiagnostics.Dump(a));
                    var mp = a.GetType().GetField("MaxPlayers", All);
                    if (mp != null) PendingMax = Convert.ToInt64(mp.GetValue(a));
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("SEED: SetPendingPrefix: " + e.Message); }
        }

        internal static Type WorldGen;
        internal static long PendingMax;   // MaxPlayers of the lobby the game is about to build a world for

        // A saved world must keep its saved seed. If something tries to overwrite it during startup
        // (this is what happened when InitializeSeedManager was rewritten by Harmony), refuse.
        private static bool SetSeedPrefix(object __instance, int value)
        {
            try
            {
                var save = Get(__instance, "_gameSaveService");
                var current = Get(__instance, "seed");
                if (save != null && current is int cur && cur > 0 && value != cur &&
                    Get(save, "IsLoadedWorld") is bool loaded && loaded &&
                    Get(save, "LoadedSeed") is int savedSeed && savedSeed == cur)
                {
                    Plugin.Log.LogWarning("SEED GUARD: blocked " + cur + " -> " + value + " (saved world keeps seed " + savedSeed + ").");
                    return false;
                }

                var st = new System.Diagnostics.StackTrace(2, false);
                var frames = st.GetFrames();
                var sb = new System.Text.StringBuilder();
                for (int i = 0; frames != null && i < frames.Length && i < 6; i++)
                {
                    var m = frames[i].GetMethod();
                    if (m == null) continue;
                    sb.Append(m.DeclaringType == null ? "" : m.DeclaringType.Name).Append("::").Append(m.Name).Append(" < ");
                }
                Plugin.Log.LogInfo("SEED: Networkseed set " + S(Get(__instance, "seed")) + " -> " + value + " by " + sb);
            }
            catch (Exception e) { Plugin.Log.LogWarning("SEED: SetSeedPrefix: " + e.Message); }
            return true;
        }

        // The game clamps a new world's party size to 8 with a literal inside InitializeSeedManager and packs the result.
        // Fix the packed value instead of rewriting that method: decode, raise PartySize to the lobby size, encode.
        private static void SetPackedPrefix(object __instance, ref ulong value)
        {
            try
            {
                int cap = Plugin.EconomyPartyMax.Value;
                if (Plugin.LogOnly.Value || Plugin.DisableEconomyPatches.Value || Plugin.UseClampTranspiler.Value || cap <= 8 || PendingMax <= 8) return;
                if (!(Get(__instance, "isServer") is bool server) || !server) return;

                var t = Type.GetType("EvilCore.WorldEconomySettings, EvilCore");
                if (t == null) return;
                var unpack = t.GetMethod("Unpack", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                var pack = t.GetMethod("Pack", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var field = t.GetField("PartySize", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (unpack == null || pack == null || field == null) { Plugin.Log.LogWarning("SEED: WorldEconomySettings Pack/Unpack/PartySize not found."); return; }

                var box = unpack.Invoke(null, new object[] { value });
                int now = Convert.ToInt32(field.GetValue(box));
                int want = (int)Math.Min(PendingMax, cap);
                if (now >= want) return;
                field.SetValue(box, (byte)want);
                var packed = (ulong)pack.Invoke(box, null);
                Plugin.Log.LogInfo("SEED: new world party size " + now + " -> " + want + " (loot scaling).");
                value = packed;
            }
            catch (Exception e) { Plugin.Log.LogWarning("SEED: SetPackedPrefix: " + e.Message); }
        }


        private static void SelectSlotPostfix(object __instance, object[] __args)
        {
            try
            {
                Plugin.Log.LogInfo("SEED: SelectSlotForContinue(" + string.Join(", ", __args.Select(S).ToArray()) + ") -> " +
                                   SaveState(__instance));
            }
            catch (Exception e) { Plugin.Log.LogWarning("SEED: SelectSlotPostfix: " + e.Message); }
        }

        private static void HostStartedPrefix(object __instance)
        {
            try { Plugin.Log.LogInfo("SEED: NotifyHostStarted " + SaveState(__instance)); }
            catch (Exception e) { Plugin.Log.LogWarning("SEED: HostStartedPrefix: " + e.Message); }
        }

        // ---- helpers ------------------------------------------------------------------------

        private static string SaveState(object svc)
        {
            if (svc == null) return "null";
            var econ = Get(svc, "LoadedEconomySettings");
            return "IsLoadedWorld=" + S(Get(svc, "IsLoadedWorld")) +
                   ", LoadedSeed=" + S(Get(svc, "LoadedSeed")) +
                   ", ActiveSlot=" + S(Get(svc, "ActiveSlot")) +
                   ", selectedSlot=" + S(Get(svc, "_selectedSlotId")) +
                   ", loadedPartySize=" + S(Get(econ, "PartySize"));
        }

        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;

        private static object Get(object o, string name)
        {
            if (o == null) return null;
            try
            {
                for (var t = o.GetType(); t != null; t = t.BaseType)
                {
                    var f = t.GetField(name, Any | BindingFlags.DeclaredOnly);
                    if (f != null) return f.GetValue(o);
                    var p = t.GetProperty(name, Any | BindingFlags.DeclaredOnly);
                    if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(o, null);
                }
            }
            catch { }
            return null;
        }

        private static string S(object o) { return o == null ? "null" : o.ToString(); }
    }
}
