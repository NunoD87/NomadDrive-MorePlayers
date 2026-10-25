using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace NomadDriveMorePlayers
{
    /// <summary>
    /// Voice chat on/off for a new lobby. The game hardcodes CreateLobbyOptions.EnableRTCRoom = true in
    /// EOSLobbyManager.CreateLobbyWithRetryAsync. We (1) clone the "game type" selector on the Create Game
    /// panel into a "Voice chat" selector and (2) rewrite EnableRTCRoom when the lobby is created.
    /// Epic caps a voice room at 16 members, so above VoiceMaxPlayers the room is never created.
    /// </summary>
    internal static class VoiceToggle
    {
        private const string Clone = "NDMP_VoiceSelector";
        private static readonly string[] OptionsOn = { "On", "Off" };

        private static object _selector;          // OptionSelector component of the clone
        private static object _sliderSelector;    // maxPlayersSelector of the same panel
        private static int _lobbySize;            // last MaxLobbyMembers the game asked for
        private static bool _limited;             // selector currently locked to "Off (too many players)"
        private static bool _limitedKnown;

        // ---- Create Game panel ------------------------------------------------------------

        internal static void PatchPanel(Harmony h, Type panel)
        {
            const BindingFlags f = BindingFlags.Instance | BindingFlags.Public |
                                   BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var configure = panel.GetMethod("ConfigureMultiplayerSelectors", f);
            var visibility = panel.GetMethod("ApplyModeVisibility", f);
            var estimate = panel.GetMethod("RequestEstimate", f);
            var confirm = panel.GetMethod("OnConfirmClicked", f);

            if (configure != null) h.Patch(configure, postfix: Hm(nameof(ConfigurePostfix)));
            else Plugin.Log.LogWarning("Voice toggle: ConfigureMultiplayerSelectors not found.");
            if (visibility != null) h.Patch(visibility, postfix: Hm(nameof(VisibilityPostfix)));
            // RequestEstimate runs on every slider change; use it to refresh the voice selector.
            if (estimate != null) h.Patch(estimate, postfix: Hm(nameof(SliderChangedPostfix)));
            if (confirm != null) h.Patch(confirm, prefix: Hm(nameof(ConfirmPrefix)));
            Plugin.Log.LogInfo("Voice toggle: Create Game panel patched.");
        }

        private static HarmonyMethod Hm(string name)
        {
            return new HarmonyMethod(typeof(VoiceToggle).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        }

        private static void ConfigurePostfix(object __instance)
        {
            try
            {
                var gameType = Field(__instance, "gameTypeSelector") as Component;
                _sliderSelector = Field(__instance, "maxPlayersSelector");
                if (gameType == null) return; // single-player layout

                var existing = gameType.transform.parent.Find(Clone);
                GameObject go;
                if (existing != null) go = existing.gameObject;
                else
                {
                    go = UnityEngine.Object.Instantiate(gameType.gameObject, gameType.transform.parent, false);
                    go.name = Clone;
                    go.transform.SetSiblingIndex(gameType.transform.GetSiblingIndex() + 1);
                }

                _selector = go.GetComponent(gameType.GetType());
                if (_selector == null) { Plugin.Log.LogWarning("Voice toggle: clone has no OptionSelector."); return; }

                // The copy carries the template's dot objects (extra squares) and its localizer (resets the label).
                ClearTemplateDots(_selector);
                foreach (var c in go.GetComponentsInChildren<Component>(true))
                    if (c != null && c.GetType().Name.IndexOf("Locali", StringComparison.OrdinalIgnoreCase) >= 0)
                        UnityEngine.Object.Destroy(c);
                SetLabel(_selector, "Voice chat");
                Plugin.Instance.StartCoroutine(RelabelNextFrame(_selector));
                _limitedKnown = false;
                ApplyState(true);
                go.SetActive((bool)(Field(__instance, "multiplayerMode") ?? false));
                Plugin.Log.LogInfo("Voice toggle: selector added to Create Game (starts " +
                                   (Plugin.VoiceChat.Value ? "On" : "Off") + ").");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Voice toggle ConfigurePostfix: " + e);
            }
        }

        private static void VisibilityPostfix(object __instance)
        {
            try
            {
                var c = _selector as Component;
                if (c == null) return;
                c.gameObject.SetActive((bool)(Field(__instance, "multiplayerMode") ?? false));
            }
            catch (Exception e) { Plugin.Log.LogError("Voice toggle VisibilityPostfix: " + e); }
        }

        private static void SliderChangedPostfix()
        {
            try { ApplyState(false); }
            catch (Exception e) { Plugin.Log.LogError("Voice toggle SliderChangedPostfix: " + e); }
        }

        // Remember the player's choice (and make it the next default) when they press Create.
        private static void ConfirmPrefix()
        {
            try
            {
                if (!IsAlive(_selector)) return;
                if (CurrentSliderSize() > Plugin.VoiceMaxPlayers.Value) return;
                bool on = SelectedIndex() == 0;
                if (Plugin.VoiceChat.Value != on) Plugin.VoiceChat.Value = on;
            }
            catch { }
        }

        // Lock the selector to "Off" when the lobby would be too big for a voice room.
        private static void ApplyState(bool force)
        {
            if (!IsAlive(_selector)) return;
            int size = CurrentSliderSize();
            bool limited = size > Plugin.VoiceMaxPlayers.Value;
            if (!force && _limitedKnown && limited == _limited) return;

            var setOptions = AccessTools.Method(_selector.GetType(), "SetOptions");
            var setValue = AccessTools.Method(_selector.GetType(), "SetValueWithoutNotify");
            var setInteractable = AccessTools.Method(_selector.GetType(), "SetInteractable");
            if (setOptions == null || setValue == null) { Plugin.Log.LogWarning("Voice toggle: OptionSelector API changed."); return; }

            string[] texts = limited
                ? new[] { "Off (max " + Plugin.VoiceMaxPlayers.Value + " players)" }
                : new[] { "On", "Off" };
            setOptions.Invoke(_selector, new[] { MakeList(setOptions.GetParameters()[0].ParameterType, texts) });
            setValue.Invoke(_selector, new object[] { limited ? 0 : (Plugin.VoiceChat.Value ? 0 : 1) });
            setInteractable?.Invoke(_selector, new object[] { !limited });
            _limited = limited;
            _limitedKnown = true;
        }

        // ---- EOS lobby creation -------------------------------------------------------------

        internal static void RememberLobbySize(uint size) { _lobbySize = (int)size; }

        // Prefix for CreateLobbyOptions.set_EnableRTCRoom(bool).
        internal static void EnableRtcPrefix(ref bool value)
        {
            try
            {
                bool wanted = value && VoiceAllowed(_lobbySize);
                Plugin.Log.LogInfo("Voice room for lobby of " + _lobbySize + ": game asked " + value +
                                   ", mod sets " + wanted +
                                   (_lobbySize > Plugin.VoiceMaxPlayers.Value ? " (over the " + Plugin.VoiceMaxPlayers.Value + "-player voice limit)" : ""));
                value = wanted;
            }
            catch (Exception e) { Plugin.Log.LogError("EnableRtcPrefix: " + e); }
        }

        private static bool VoiceAllowed(int lobbySize)
        {
            if (lobbySize > Plugin.VoiceMaxPlayers.Value) return false;
            if (IsAlive(_selector) && ((Component)_selector).gameObject.activeInHierarchy)
                return SelectedIndex() == 0;
            return Plugin.VoiceChat.Value; // lobby made without the panel (e.g. a solo world made multiplayer)
        }

        // ---- helpers ------------------------------------------------------------------------

        private static bool IsAlive(object o) { var c = o as UnityEngine.Object; return c != null; }

        private static int SelectedIndex()
        {
            var p = _selector.GetType().GetProperty("CurrentIndex", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return p == null ? 0 : Convert.ToInt32(p.GetValue(_selector, null));
        }

        private static int CurrentSliderSize()
        {
            if (!IsAlive(_sliderSelector)) return 0;
            var p = _sliderSelector.GetType().GetProperty("RangeValue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return p == null ? 0 : (int)Math.Round(Convert.ToSingle(p.GetValue(_sliderSelector, null)));
        }

        private static object MakeList(Type paramType, string[] texts)
        {
            if (paramType.IsAssignableFrom(typeof(List<string>))) return new List<string>(texts);
            if (paramType.IsAssignableFrom(typeof(string[]))) return texts;
            throw new InvalidOperationException("Unsupported SetOptions parameter " + paramType);
        }

        private static void ClearTemplateDots(object sel)
        {
            var d = AccessTools.Field(sel.GetType(), "dotContainer")?.GetValue(sel);
            var t = d as Transform ?? (d as Component)?.transform ?? (d as GameObject)?.transform;
            if (t == null) return;
            for (int i = t.childCount - 1; i >= 0; i--) UnityEngine.Object.DestroyImmediate(t.GetChild(i).gameObject);
        }

        private static System.Collections.IEnumerator RelabelNextFrame(object sel)
        {
            yield return null;
            yield return null;
            if (IsAlive(sel)) SetLabel(sel, "Voice chat");
        }

        private static void SetLabel(object selector, string text)
        {
            var label = selector.GetType().GetProperty("LabelText", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(selector, null);
            if (label == null) return;
            label.GetType().GetProperty("text")?.SetValue(label, text, null);
        }

        private static object Field(object o, string name)
        {
            if (o == null) return null;
            return AccessTools.Field(o.GetType(), name)?.GetValue(o);
        }
    }
}
