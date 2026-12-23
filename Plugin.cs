#pragma warning disable CA1416
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using TMPro;
using UnityEngine;
using EHS;
using UnityEngine.InputSystem.Samples.RebindUI;
using UnityEngine.SceneManagement;

namespace KoreanTranslatorMod
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BasePlugin
    {
        public const string PluginGuid = "local.fih.koreantranslator";
        public const string PluginName = "Korean Translator";
        public const string PluginVersion = "1.2.1";

        internal static ManualLogSource Logger;

        internal static ConfigEntry<bool> Enabled, Online, LogUntranslated, TranslateMixedText;
        internal static ConfigEntry<int> OnlineMinWords;
        internal static ConfigEntry<KeyCode> ToggleKey;
        internal static ConfigEntry<string> FontFamilies, NeverTranslate;
        internal static ConfigEntry<float> ScanInterval, ScanBudgetMs, PrewarmBudgetMs;
        internal static ConfigEntry<bool> PrewarmGlyphs, PerfLog;

        public override void Load()
        {
            Logger = Log;

            Enabled = Config.Bind("General", "Enabled", true,
                "Translate the game's English text to Korean. In game, hold Ctrl and press ToggleKey to switch it on or off.");
            ToggleKey = Config.Bind("General", "ToggleKey", KeyCode.K,
                "Hold Ctrl and press this key to switch the translation on or off. Ctrl+Shift+this key reloads custom_translations.txt.");
            Online = Config.Bind("Translation", "OnlineTranslation", true,
                "Machine-translate sentences that are not in the dictionary, using Google Translate over the internet. " +
                "Results are cached on disk. Turn this off to use only the dictionary files.");
            OnlineMinWords = Config.Bind("Translation", "OnlineMinWords", 2,
                "Only machine-translate text with at least this many words. Keeps player names and single words untouched.");
            TranslateMixedText = Config.Bind("Translation", "TranslateMixedText", false,
                "Also translate English words that sit inside text that already contains Korean. " +
                "Off by default, so the game's own Korean and player names inside Korean sentences are never changed.");
            LogUntranslated = Config.Bind("Translation", "LogUntranslated", true,
                "Write English text that has no translation to untranslated.txt, so it can be added to the dictionary.");
            FontFamilies = Config.Bind("Font", "KoreanFonts",
                "Malgun Gothic,NanumGothic,Noto Sans CJK KR,Apple SD Gothic Neo,Gulim,Batang",
                "Korean fonts to try, in order, comma separated. The game's own fonts have no Korean letters.");
            NeverTranslate = Config.Bind("Translation", "NeverTranslate", "Steam,Flipping is Hard,English",
                "English brand/name phrases to preserve wherever they occur, comma separated.");
            ScanInterval = Config.Bind("Performance", "ScanInterval", 1.5f,
                "Seconds between checks of on-screen text that was not set through code. Higher = less work.");
            ScanBudgetMs = Config.Bind("Performance", "ScanBudgetMs", 0.8f,
                "The most time (milliseconds) the mod may spend checking text in any single frame. Lower = smoother, but slower to catch untouched text.");
            PrewarmGlyphs = Config.Bind("Performance", "PrepareKoreanLetters", true,
                "Prepare the Korean letters the dictionary uses in small steps after startup, so they never stall a frame the first time they appear.");
            PrewarmBudgetMs = Config.Bind("Performance", "PrepareBudgetMs", 1.5f,
                "The most time (milliseconds) per frame spent preparing Korean letters.");
            PerfLog = Config.Bind("Performance", "PerformanceLog", true,
                "Write a one-line performance summary to the BepInEx log once a minute, so a stutter can be traced to its cause.");

            Settings.Enabled = Enabled.Value;
            Settings.Online = Online.Value;
            Settings.LogUntranslated = LogUntranslated.Value;
            Settings.TranslateMixedText = TranslateMixedText.Value;
            Settings.OnlineMinWords = Math.Max(1, OnlineMinWords.Value);
            string[] never = NeverTranslate.Value.Split(',');
            for (int i = 0; i < never.Length; i++)
                if (never[i].Trim().Length > 0) Settings.NeverTranslate.Add(never[i].Trim());
            Settings.Info = LogInfoText;
            Settings.Warn = LogWarnText;

            LoadFiles();
            TextEngine.WarmUpBackgroundWork();

            if (Settings.Online)
            {
                try { OnlineWorker.Start(); }
                catch (Exception e)
                {
                    Settings.Online = false;
                    Logger.LogWarning("Online translation could not start; using dictionary/cache only: " + e.Message);
                }
            }

            try
            {
                ClassInjector.RegisterTypeInIl2Cpp<TranslatorBehaviour>();
                AddComponent<TranslatorBehaviour>();
            }
            catch (Exception e)
            {
                Logger.LogError("Could not register the translator component: " + e);
                return;
            }

            // Each hook is patched on its own: if one fails, the periodic scan still translates text.
            var harmony = new Harmony(PluginGuid);
            PatchOne(harmony, typeof(TextSetterPatch));

            // The TMP_Text.SetText overload hooks of version 1.0.0 recursed through IL2CPP and overflowed
            // the stack, so they are gone. The periodic scan picks up text changed that way instead.
            Logger.LogInfo("Stability mode: only the TMP_Text.text hook is active; the periodic scan covers SetText.");

            Logger.LogInfo($"{PluginName} {PluginVersion} loaded. " +
                           $"{TextEngine.DictionarySize} dictionary entries, {TextEngine.AutoCacheSize} cached translations. " +
                           $"Ctrl+{ToggleKey.Value} toggles it.");
        }

        private static void LogInfoText(string s) { Logger.LogInfo(s); }
        private static void LogWarnText(string s) { Logger.LogWarning(s); }

        private static void PatchOne(Harmony harmony, Type patchClass)
        {
            try
            {
                harmony.PatchAll(patchClass);
                Logger.LogInfo("Hook OK: " + patchClass.Name);
            }
            catch (Exception e)
            {
                Logger.LogWarning($"Hook FAILED: {patchClass.Name} ({e.GetType().Name}: {e.Message}). The periodic scan will cover it.");
            }
        }

        private static string ReadEmbedded(string name)
        {
            Assembly asm = typeof(Plugin).Assembly;
            using (Stream s = asm.GetManifestResourceStream(name))
            {
                if (s == null) return "";
                using (var r = new StreamReader(s, System.Text.Encoding.UTF8))
                    return r.ReadToEnd();
            }
        }

        private static string DictionaryFolder()
        {
            string dir = Path.Combine(Paths.BepInExRootPath, "KoreanTranslator");
            Directory.CreateDirectory(dir);
            return dir;
        }

        // Loads the built-in dictionary and then your own custom_translations.txt, which overrides it.
        // Used at startup and by the reload hotkey. A problem with the custom file never stops the plugin.
        internal static void LoadDictionaries(bool announce)
        {
            string dir = Settings.DataDir;
            int builtIn = TextEngine.LoadDictionary(ReadEmbedded("translations.txt"));
            if (builtIn == 0)
                Logger.LogWarning("The built-in dictionary is empty or missing from the plugin DLL. Rebuild with translations.txt next to the .csproj.");

            string custom = Path.Combine(dir, "custom_translations.txt");
            int mine = 0;
            try
            {
                if (File.Exists(custom))
                {
                    mine = TextEngine.LoadDictionary(File.ReadAllText(custom, System.Text.Encoding.UTF8));
                }
                else
                {
                    File.WriteAllText(custom,
                        "# Your own translations. One per line:  English text <TAB> Korean text\n" +
                        "# Entries here override the built-in dictionary. Use \\n for a line break.\n" +
                        "# Use {0}, {1} ... where a number appears:  Score {0}<TAB>점수 {0}\n" +
                        "# Lines starting with # are ignored.\n" +
                        "# IMPORTANT: save this file as UTF-8 (in Notepad: Save As > Encoding > UTF-8), or the Korean text will break.\n" +
                        "# In game, press Ctrl+Shift+K to reload this file without restarting.\n",
                        new System.Text.UTF8Encoding(true));
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning("Could not read or create custom_translations.txt; using the built-in dictionary only: " + e.Message);
            }

            if (announce) Logger.LogInfo($"Dictionary: {builtIn} built-in, {mine} custom. Files are in {dir}");
        }

        private static void LoadFiles()
        {
            string dir;
            try { dir = DictionaryFolder(); }
            catch (Exception e)
            {
                // Fall back to a folder next to the plugin so startup still works.
                Logger.LogWarning("Could not create the BepInEx\\KoreanTranslator folder; using the plugin folder instead: " + e.Message);
                dir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? ".";
            }
            Settings.DataDir = dir;

            LoadDictionaries(true);

            // Machine translations remembered from earlier sessions. A damaged or locked
            // cache must not prevent the game/plugin from starting.
            try { TextEngine.LoadAutoCache(Path.Combine(dir, "auto_cache.txt")); }
            catch (Exception e) { Logger.LogWarning("Could not load auto_cache.txt; starting with an empty online cache: " + e.Message); }
            try { TextEngine.LoadSeenUntranslated(Path.Combine(dir, "untranslated.txt")); }
            catch (Exception e) { Logger.LogWarning("Could not load untranslated.txt; untranslated logging will start fresh: " + e.Message); }
        }
    }

    // ---------- hooks: every text change goes through these ----------

    [HarmonyPatch(typeof(TMP_Text), nameof(TMP_Text.text), MethodType.Setter)]
    internal static class TextSetterPatch
    {
        private static void Prefix(TMP_Text __instance, ref string value)
        {
            Glue.HookText(__instance, ref value);
        }
    }

    // ---------- Unity side of the translation ----------

    internal static class Glue
    {
        internal static bool InHook;
        private static bool hookErrorLogged;
        private static bool classificationErrorLogged;

        private static readonly Dictionary<int, string> originals = new Dictionary<int, string>();
        private static readonly Dictionary<int, string> translatedValues = new Dictionary<int, string>();
        private static readonly Dictionary<int, TMP_Text> comps = new Dictionary<int, TMP_Text>();
        private static readonly Dictionary<int, Kind> kindCache = new Dictionary<int, Kind>();

        // ---------- end credits: people's names must never be translated ----------

        private static bool creditsNamesLoaded;
        private static bool creditsSceneChecked;
        private static float lastCreditsRefresh = -100f;

        // Backup for the detection above: once per scene, look for the credits builder directly.
        internal static void CheckCreditsOncePerScene()
        {
            if (creditsSceneChecked || creditsNamesLoaded) return;
            creditsSceneChecked = true;
            try
            {
                CreditsContentBuilder builder = UnityEngine.Object.FindObjectOfType<CreditsContentBuilder>(true);
                if (builder != null) RefreshCreditsNames(builder);
            }
            catch (Exception) { }
        }

        private static bool IsCreditsUi(TMP_Text t, out CreditsContentBuilder builder)
        {
            builder = t.GetComponentInParent<CreditsContentBuilder>(true);
            if (builder != null) return true;
            return t.GetComponentInParent<GameEndScreenView>(true) != null;
        }

        private static void EnsureCreditsNames(CreditsContentBuilder builder)
        {
            if (creditsNamesLoaded) return;
            float now = Time.unscaledTime;
            if (now - lastCreditsRefresh < 2f) return;
            lastCreditsRefresh = now;
            RefreshCreditsNames(builder);
        }

        // Reads the names the game itself lists: its "do not localize" texts and the name/nickname columns of the
        // credits sheet, plus the exact display text the game builds for each person.
        private static void RefreshCreditsNames(CreditsContentBuilder builder)
        {
            try
            {
                var names = new List<string>();
                var people = new List<string[]>();

                CreditsDataSO direct = null;
                try { direct = builder != null ? builder.creditsData : null; } catch (Exception) { }

                if (direct != null) CollectCreditsNames(direct, names, people);
                else
                {
                    var all = UnityEngine.Resources.FindObjectsOfTypeAll<CreditsDataSO>();
                    for (int i = 0; i < all.Length; i++)
                        if (all[i] != null) CollectCreditsNames(all[i], names, people);
                }

                if (builder != null)
                {
                    for (int i = 0; i < people.Count && i < 3000; i++)
                    {
                        try
                        {
                            string shown = builder.BuildDisplayName(people[i][0], people[i][1]);
                            if (!string.IsNullOrWhiteSpace(shown)) names.Add(shown);
                        }
                        catch (Exception) { break; }
                    }
                }

                int added = TextEngine.SetProtectedNames(names);
                if (names.Count > 0) creditsNamesLoaded = true;
                if (added > 0) Plugin.Logger.LogInfo($"Credits: protecting {added} names from translation.");
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("Could not read the credits names (the credits text will still be dictionary-only): " + e.Message);
            }
        }

        private static void CollectCreditsNames(CreditsDataSO data, List<string> names, List<string[]> people)
        {
            try
            {
                var list = data.nonLocalizedTexts;
                if (list != null)
                    for (int i = 0; i < list.Count; i++)
                        if (!string.IsNullOrWhiteSpace(list[i])) names.Add(list[i]);
            }
            catch (Exception) { }

            try
            {
                TextAsset sheet = data.SheetDump;
                string raw = sheet != null ? sheet.text : null;
                if (string.IsNullOrEmpty(raw)) return;

                // Columns: 0 text area, 1 header, 2 name, 3 nickname, 4 title.
                foreach (List<string> row in ParseCsvRows(raw))
                {
                    string name = row.Count > 2 ? row[2].Trim() : "";
                    string nick = row.Count > 3 ? row[3].Trim() : "";
                    if (name.Length > 0) names.Add(name);
                    if (nick.Length > 0) names.Add(nick);
                    if (name.Length > 0 || nick.Length > 0)
                    {
                        people.Add(new string[] { name, nick });
                        if (name.Length > 0 && nick.Length > 0)
                        {
                            names.Add(name + " \"" + nick + "\"");
                            names.Add(name + " (" + nick + ")");
                            names.Add(name + " '" + nick + "'");
                        }
                    }
                }
            }
            catch (Exception) { }
        }

        // Minimal CSV reader: quoted fields, doubled quotes, CRLF, leading BOM.
        private static List<List<string>> ParseCsvRows(string text)
        {
            var rows = new List<List<string>>();
            var row = new List<string>();
            var cell = new System.Text.StringBuilder();
            bool quoted = false;
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (quoted)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                        else quoted = false;
                    }
                    else cell.Append(ch);
                }
                else if (ch == '"' && cell.Length == 0) quoted = true; // a quote only opens a field at its start
                else if (ch == ',') { row.Add(cell.ToString()); cell.Clear(); }
                else if (ch == '\n' || ch == '\r')
                {
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    row.Add(cell.ToString()); cell.Clear();
                    rows.Add(row); row = new List<string>();
                }
                else cell.Append(ch);
            }
            if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
            return rows;
        }

        private static string TranslateFor(Kind kind, string text)
        {
            if (kind == Kind.Credits) return TextEngine.TranslateCredits(text);
            return TextEngine.Translate(text, kind == Kind.Trusted);
        }

        // Text boxes of the game's dialogue (line text and speaker-name box). Real game text, never player text.
        private static readonly HashSet<int> dialogueTextIds = new HashSet<int>();

        internal static void RefreshDialogueTexts()
        {
            try
            {
                try
                {
                    var presenters = UnityEngine.Object.FindObjectsByType<Yarn.Unity.LinePresenter>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    for (int i = 0; i < presenters.Length; i++) AddDialoguePresenter(presenters[i]);
                }
                catch (Exception)
                {
                    var presenters = UnityEngine.Object.FindObjectsOfType<Yarn.Unity.LinePresenter>(true);
                    for (int i = 0; i < presenters.Length; i++) AddDialoguePresenter(presenters[i]);
                }
            }
            catch (Exception) { }
        }

        private static void AddDialoguePresenter(Yarn.Unity.LinePresenter presenter)
        {
            if (presenter == null) return;
            AddDialogueText(presenter.lineText);
            AddDialogueText(presenter.characterNameText);
        }

        private static void AddDialogueText(TMP_Text t)
        {
            if (t == null) return;
            int id = t.GetInstanceID();
            if (dialogueTextIds.Add(id)) ForgetClassification(id); // classify again, now as dialogue
        }
        internal enum Kind
        {
            Other = 0,   // text set by code (version text, timers, lobby names ...): handled carefully
            Trusted = 1, // one of the game's localized labels: always safe to translate
            Skip = 2,    // player names, text the player types, key names: never translated
            Credits = 3  // end credits / end screen: official role and header translations only, names are never touched
        }

        // ---------- performance counters (summarised in the log once a minute) ----------
        internal static long HookCalls, HookTicks, HookWorstTicks;
        internal static int ScanRuns;
        internal static long ScanFindTicks, ScanFindWorstTicks, ScanSliceTicks, ScanSliceWorstTicks;

        internal static void ResetCounters()
        {
            HookCalls = 0; HookTicks = 0; HookWorstTicks = 0;
            ScanRuns = 0; ScanFindTicks = 0; ScanFindWorstTicks = 0; ScanSliceTicks = 0; ScanSliceWorstTicks = 0;
        }

        // Set when the hook sees a text box it has not classified before: new UI is appearing on screen.
        internal static bool NewInstanceSeen;

        internal static bool ConsumeNewInstanceSignal()
        {
            bool seen = NewInstanceSeen;
            NewInstanceSeen = false;
            return seen;
        }

        // Text boxes that are waiting for a machine translation, so only they are re-checked when it arrives.
        private static readonly Dictionary<int, TMP_Text> pendingComps = new Dictionary<int, TMP_Text>();

        internal static int PendingCount { get { return pendingComps.Count; } }
        internal static int KindCacheCount { get { return kindCache.Count; } }

        private static void MarkPending(TMP_Text t)
        {
            if (pendingComps.Count >= 500) pendingComps.Clear();
            pendingComps[t.GetInstanceID()] = t;
        }

        internal static void CollectPending(List<TMP_Text> into)
        {
            foreach (KeyValuePair<int, TMP_Text> kv in pendingComps) into.Add(kv.Value);
            pendingComps.Clear();
        }

        private static void ForgetClassification(int id)
        {
            kindCache.Remove(id);
        }

        // Works out once per text box what kind of text it holds, using the game's own components.
        // The answer is cached by instance ID: one dictionary lookup per call afterwards. Unity never reuses an
        // instance ID, so a cached answer cannot go stale that way. (Earlier versions re-walked the whole parent
        // chain on every call, which was the main source of stutter.)
        // If any Unity/IL2CPP query fails, fail closed rather than treating the component as
        // ordinary text and risking translation of a player name or text-input field.
        internal static Kind Classify(TMP_Text t)
        {
            int id = -1;
            try
            {
                if (ReferenceEquals(t, null)) return Kind.Skip;
                id = t.GetInstanceID();

                Kind cachedKind;
                if (kindCache.TryGetValue(id, out cachedKind)) return cachedKind;

                Kind kind = ClassifyFresh(t, id);
                if (kindCache.Count > 8000) kindCache.Clear(); // only bounds memory
                kindCache[id] = kind;
                return kind;
            }
            catch (Exception e)
            {
                if (id >= 0) ForgetClassification(id);
                if (!classificationErrorLogged)
                {
                    classificationErrorLogged = true;
                    try { Plugin.Logger.LogWarning("UI classification failed; the affected text will be left untranslated. Further classification warnings are hidden: " + e.Message); }
                    catch (Exception) { }
                }
                return Kind.Skip;
            }
        }

        private static Kind ClassifyFresh(TMP_Text t, int id)
        {
            Kind kind = Kind.Other;
            if (t.GetComponentInParent<PlayerNicknameFollower>(true) != null)
            {
                kind = Kind.Skip; // a player's name tag
            }
            else
            {
                TMP_InputField field = t.GetComponentInParent<TMP_InputField>(true);
                if (field != null && !string.Equals(t.name, "Placeholder", StringComparison.OrdinalIgnoreCase))
                {
                    kind = Kind.Skip; // text the player types
                }
                else
                {
                    RebindActionUI rebind = t.GetComponentInParent<RebindActionUI>(true);
                    CreditsContentBuilder creditsBuilder;
                    if (rebind != null) kind = ClassifyRebind(rebind, t);
                    else if (IsCreditsUi(t, out creditsBuilder))
                    {
                        // The credits put every name and role in a localized label, so "localized" does NOT mean safe here.
                        kind = Kind.Credits;
                        EnsureCreditsNames(creditsBuilder);
                    }
                    else if (IsLocalizedUi(t) || dialogueTextIds.Contains(id)) kind = Kind.Trusted;
                }
            }
            return kind;
        }

        // In the key bindings list the action name ("Move Forward") is translated,
        // but the key itself ("Space", "Back") must stay as it is.
        private static Kind ClassifyRebind(RebindActionUI rebind, TMP_Text t)
        {
            int id = t.GetInstanceID();
            try
            {
                // The Input System sample has used different member visibility/names across
                // package versions. Reflection avoids a compile-time dependency on one field.
                Type type = rebind.GetType();
                while (type != null)
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                    FieldInfo field = type.GetField("m_BindingText", flags);
                    if (field != null && field.GetValue(rebind) is TMP_Text fieldText)
                        return fieldText.GetInstanceID() == id ? Kind.Skip : Kind.Trusted;

                    PropertyInfo property = type.GetProperty("m_BindingText", flags) ??
                                            type.GetProperty("bindingText", flags) ??
                                            type.GetProperty("BindingText", flags);
                    if (property != null && property.GetIndexParameters().Length == 0 && property.GetValue(rebind, null) is TMP_Text propertyText)
                        return propertyText.GetInstanceID() == id ? Kind.Skip : Kind.Trusted;
                    type = type.BaseType;
                }
            }
            catch (Exception) { }
            // If the binding text cannot be identified, conservatively leave it untranslated.
            return Kind.Skip;
        }

        private static bool IsLocalizedUi(TMP_Text t)
        {
            return t.GetComponentInParent<LocalizedUIText>(true) != null
                || t.GetComponentInParent<LocalizedCompositeUIText>(true) != null
                || t.GetComponentInParent<LocalizedListUIText>(true) != null
                || t.GetComponentInParent<LocalizedDropdown>(true) != null;
        }

        private static void Remember(TMP_Text t, string original, string translated)
        {
            int id = t.GetInstanceID();
            originals[id] = original;
            translatedValues[id] = translated;
            comps[id] = t;

            if (comps.Count > 4000 && comps.Count % 512 == 0) Prune();
        }

        private static void Prune()
        {
            var dead = new List<int>();
            foreach (KeyValuePair<int, TMP_Text> kv in comps)
                if (kv.Value == null) dead.Add(kv.Key);

            for (int i = 0; i < dead.Count; i++)
            {
                comps.Remove(dead[i]);
                originals.Remove(dead[i]);
                translatedValues.Remove(dead[i]);
                ForgetClassification(dead[i]);
            }
        }

        internal static void ClearCaches()
        {
            creditsNamesLoaded = false;
            creditsSceneChecked = false;
            kindCache.Clear();
            pendingComps.Clear();
            Prune();
        }

        private static void Forget(TMP_Text t)
        {
            int id = t.GetInstanceID();
            originals.Remove(id);
            translatedValues.Remove(id);
            comps.Remove(id);
        }

        // Called from the hooks, right before the game sets some text.
        internal static void HookText(TMP_Text instance, ref string value)
        {
            if (InHook || !Settings.Enabled || ReferenceEquals(instance, null)) return;

            int id = instance.GetInstanceID();
            string previousTranslated;
            if (translatedValues.TryGetValue(id, out previousTranslated))
            {
                // If the game writes back our previous output, keep the saved English source.
                if (string.Equals(value, previousTranslated, StringComparison.Ordinal)) return;
                originals[id] = value ?? string.Empty; // includes a game clearing the text box
                translatedValues.Remove(id);
            }

            if (string.IsNullOrEmpty(value) || !TextEngine.HasLatinWord(value)) return; // empty, numbers, timers and symbols: nothing to do

            if (!kindCache.ContainsKey(id)) NewInstanceSeen = true; // new UI is appearing: schedule a quick look at its other text

            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            InHook = true;
            try
            {
                Kind kind = Classify(instance);
                if (kind == Kind.Skip)
                {
                    Forget(instance);
                    return;
                }

                string translated = TranslateFor(kind, value);
                if (TextEngine.LastResultPending) MarkPending(instance);
                if (translated != null && !string.Equals(translated, value, StringComparison.Ordinal))
                {
                    Remember(instance, value, translated);
                    value = translated;
                }
            }
            catch (Exception e)
            {
                if (!hookErrorLogged)
                {
                    hookErrorLogged = true;
                    Plugin.Logger.LogError("Text hook error (further errors hidden): " + e);
                }
            }
            finally
            {
                InHook = false;
                long took = System.Diagnostics.Stopwatch.GetTimestamp() - started;
                HookCalls++;
                HookTicks += took;
                if (took > HookWorstTicks) HookWorstTicks = took;
            }
        }

        // Called by the periodic scan for text that was never set through the hooked setter.
        internal static void ScanOne(TMP_Text t)
        {
            if (t == null) return; // one native check: the object may have been destroyed since the snapshot

            int id = t.GetInstanceID();
            string current = t.text;
            string source = current;
            string previousTranslated;
            bool wasTranslated = false;
            if (translatedValues.TryGetValue(id, out previousTranslated))
            {
                if (string.Equals(current, previousTranslated, StringComparison.Ordinal))
                {
                    // Re-evaluate the saved source even when the visible output has not
                    // changed. This lets partial translations complete when online results
                    // arrive later, without losing the original English text.
                    if (!originals.TryGetValue(id, out source)) return;
                    wasTranslated = true;
                }
                else
                {
                    originals[id] = current ?? string.Empty;
                    translatedValues.Remove(id);
                    source = current;
                }
            }
            if (string.IsNullOrEmpty(source) || !TextEngine.HasLatinWord(source)) return; // cheap exit before any classification

            Kind kind = Classify(t);
            if (kind == Kind.Skip)
            {
                if (wasTranslated && !string.Equals(current, source, StringComparison.Ordinal))
                {
                    InHook = true;
                    try { t.text = source; }
                    catch (Exception e) { Plugin.Logger.LogWarning("Could not restore text after reclassifying it as input/name text: " + e.Message); }
                    finally { InHook = false; }
                }
                Forget(t);
                return;
            }

            string translated = TranslateFor(kind, source);
            if (TextEngine.LastResultPending) MarkPending(t);
            if (translated == null || string.Equals(translated, current, StringComparison.Ordinal)) return;

            Remember(t, source, translated);
            InHook = true;
            try { t.text = translated; }
            finally { InHook = false; }
        }

        // Switching the translation off puts the English text back.
        internal static void RestoreAll()
        {
            int restored = 0;
            int failed = 0;
            var removeIds = new List<int>();
            InHook = true;
            try
            {
                foreach (KeyValuePair<int, TMP_Text> kv in comps)
                {
                    string original;
                    if (kv.Value == null || !originals.TryGetValue(kv.Key, out original))
                    {
                        removeIds.Add(kv.Key);
                        continue;
                    }
                    try
                    {
                        kv.Value.text = original;
                        restored++;
                        removeIds.Add(kv.Key);
                    }
                    catch (Exception e)
                    {
                        // Keep failed entries tracked so a later toggle-off can retry.
                        failed++;
                        if (failed <= 5) Plugin.Logger.LogWarning("Could not restore one text component; keeping it tracked for a retry: " + e.Message);
                    }
                }
            }
            finally { InHook = false; }

            for (int i = 0; i < removeIds.Count; i++)
            {
                int id = removeIds[i];
                comps.Remove(id);
                originals.Remove(id);
                translatedValues.Remove(id);
            }
            Plugin.Logger.LogInfo($"Restored original text on {restored} components; {failed} components remain tracked for retry.");
        }

    }

    // ---------- Korean font ----------

    internal static class KoreanFont
    {
        internal static bool Done;
        private static int attempts;

        // The game's fonts have no Hangul. Add a Korean system font as a global fallback.
        internal static void TryInit()
        {
            if (Done || attempts >= 5) return;
            attempts++;

            try
            {
                string[] families = Plugin.FontFamilies.Value.Split(',');
                TMP_FontAsset asset = null;
                string used = null;

                for (int i = 0; i < families.Length && asset == null; i++)
                {
                    string family = families[i].Trim();
                    if (family.Length == 0) continue;

                    try { asset = TMP_FontAsset.CreateFontAsset(family, "Regular", 90); }
                    catch (Exception e) { Plugin.Logger.LogInfo($"Font '{family}' not usable: {e.Message}"); }
                    if (asset != null) used = family;
                }

                if (asset == null)
                {
                    for (int i = 0; i < families.Length && asset == null; i++)
                    {
                        string family = families[i].Trim();
                        if (family.Length == 0) continue;

                        try
                        {
                            Font font = Font.CreateDynamicFontFromOSFont(family, 90);
                            if (font != null) asset = TMP_FontAsset.CreateFontAsset(font);
                        }
                        catch (Exception) { }
                        if (asset != null) used = family;
                    }
                }

                if (asset == null)
                {
                    Plugin.Logger.LogWarning($"No Korean font found (attempt {attempts}). Korean text will show as empty boxes. " +
                                             "Set a font you have installed in the config (Font > KoreanFonts).");
                    return;
                }

                asset.isMultiAtlasTexturesEnabled = true;

                Il2CppSystem.Collections.Generic.List<TMP_FontAsset> list = TMP_Settings.fallbackFontAssets;
                if (list == null)
                {
                    list = new Il2CppSystem.Collections.Generic.List<TMP_FontAsset>();
                    TMP_Settings.fallbackFontAssets = list;
                }
                list.Add(asset);

                fontAsset = asset;
                Done = true;
                Plugin.Logger.LogInfo("Korean font ready: " + used);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError("Korean font setup failed (attempt " + attempts + "): " + e);
            }
        }

        // ---------- letter preparation ----------
        // A dynamic font draws each Korean letter the first time it is needed, and that stalls the frame that needs it
        // (a menu opening, a new dialogue line). The letters the dictionary uses are prepared in small,
        // time-limited steps after startup instead, so they are ready before the text shows up.

        private static TMP_FontAsset fontAsset;
        private static string prewarmChars;
        private static int prewarmIndex;
        private static bool prewarmDisabled;
        private static bool prewarmLogged;
        private static long prewarmTicks;

        internal static void RestartPrewarm()
        {
            prewarmChars = null; // pick up letters from a reloaded dictionary; letters already prepared are cheap to re-add
            prewarmLogged = false;
        }

        internal static string PrewarmStatus()
        {
            if (!Plugin.PrewarmGlyphs.Value) return "letter preparation off";
            if (prewarmDisabled) return "letter preparation stopped";
            if (prewarmChars == null) return "letter preparation waiting";
            return "letters " + prewarmIndex + "/" + prewarmChars.Length;
        }

        internal static void PrewarmStep()
        {
            if (!Done || prewarmDisabled || fontAsset == null || !Plugin.PrewarmGlyphs.Value) return;

            if (prewarmChars == null)
            {
                prewarmChars = TextEngine.CollectKoreanCharacters();
                prewarmIndex = 0;
                prewarmTicks = 0;
                Plugin.Logger.LogInfo("Preparing " + prewarmChars.Length + " Korean letters in small steps so they never stall a frame later.");
            }

            if (prewarmIndex >= prewarmChars.Length)
            {
                if (!prewarmLogged)
                {
                    prewarmLogged = true;
                    double ms = prewarmTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    Plugin.Logger.LogInfo("Korean letters ready: " + prewarmChars.Length + " prepared using " + ms.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " ms of work.");
                }
                return;
            }

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            long budget = (long)(Math.Max(0.2f, Plugin.PrewarmBudgetMs.Value) * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            try
            {
                while (prewarmIndex < prewarmChars.Length)
                {
                    int n = Math.Min(6, prewarmChars.Length - prewarmIndex);
                    string chunk = prewarmChars.Substring(prewarmIndex, n);
                    prewarmIndex += n;
                    fontAsset.TryAddCharacters(chunk, false);
                    if (System.Diagnostics.Stopwatch.GetTimestamp() - start >= budget) break;
                }
            }
            catch (Exception e)
            {
                prewarmDisabled = true;
                Plugin.Logger.LogWarning("Korean letter preparation stopped (the game still works; letters are drawn when first needed): " + e.Message);
            }
            prewarmTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
        }
    }

    // ---------- runs every frame ----------

    public class TranslatorBehaviour : MonoBehaviour
    {
        // Keep the List<TMP_Text> conversion used by the existing IL2CPP build; Unity's
        // interop array wrapper is not guaranteed to be a managed TMP_Text[] in every build.
        private readonly List<TMP_Text> work = new List<TMP_Text>();      // the regular scan, spread over frames
        private readonly List<TMP_Text> priority = new List<TMP_Text>();  // text boxes that were waiting for a machine translation
        private int workIndex;
        private int priorityIndex;

        private const float FullScanSeconds = 30f; // how often hidden (inactive) text boxes are checked
        private const int MaxItemsPerFrame = 120;

        private float nextFast, nextFull, nextFlush, nextSceneCheck, nextFont, nextPerf = 60f, lastTriggeredScan = -100f;
        private int lastScene = int.MinValue;
        private bool keyBroken;
        private bool findFallbackLogged;
        private int errors;
        private int scanItemErrors;

        public TranslatorBehaviour(IntPtr ptr) : base(ptr) { }

        private void Update()
        {
            try
            {
                float now = Time.unscaledTime;

                HandleHotkey();

                if (!KoreanFont.Done && now >= nextFont)
                {
                    nextFont = now + 2f;
                    KoreanFont.TryInit();
                }

                if (now >= nextSceneCheck)
                {
                    nextSceneCheck = now + 0.5f;
                    int scene = SceneManager.GetActiveScene().handle;
                    if (scene != lastScene)
                    {
                        lastScene = scene;
                        nextFull = 0f; // new scene: check everything, including hidden menus
                        Glue.ClearCaches();
                    }
                }

                if (Settings.Enabled)
                {
                    ScheduleScans(now);
                    ProcessWork();
                }

                KoreanFont.PrewarmStep();

                if (now >= nextFlush)
                {
                    nextFlush = now + 15f;
                    TextEngine.FlushUntranslated();
                }

                ReportPerformance(now);
            }
            catch (Exception e)
            {
                if (++errors <= 5) Plugin.Logger.LogError(e);
            }
        }

        private void HandleHotkey()
        {
            if (keyBroken) return;

            try
            {
                // One cheap check per frame in the normal case: nothing happens unless Ctrl is held.
                if (!Input.GetKey(KeyCode.LeftControl)) return;
                if (!Input.GetKeyDown(Plugin.ToggleKey.Value)) return;

                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                if (shift)
                {
                    // Reload the dictionaries, put the English back, and translate everything again with the new wording.
                    Glue.RestoreAll();
                    Plugin.LoadDictionaries(true);
                    KoreanFont.RestartPrewarm();
                    nextFull = 0f;
                    Plugin.Logger.LogInfo("Dictionaries reloaded.");
                }
                else
                {
                    Settings.Enabled = !Settings.Enabled;
                    if (Settings.Enabled) nextFull = 0f;
                    else Glue.RestoreAll();

                    Plugin.Logger.LogInfo("Korean translation " + (Settings.Enabled ? "ON" : "OFF"));
                }
            }
            catch (Exception e)
            {
                keyBroken = true;
                Plugin.Logger.LogWarning("Hotkey polling failed, the toggle key is disabled: " + e.Message);
            }
        }

        private float GetScanInterval()
        {
            float interval = Plugin.ScanInterval.Value;
            if (float.IsNaN(interval) || float.IsInfinity(interval)) interval = 1.5f;
            return Math.Max(0.25f, Math.Min(30f, interval));
        }

        private void ScheduleScans(float now)
        {
            // A machine translation arrived: re-check only the few text boxes that were waiting for it,
            // instead of scanning every text box on screen.
            if (TextEngine.RescanRequested)
            {
                TextEngine.RescanRequested = false;
                if (priorityIndex >= priority.Count)
                {
                    priority.Clear();
                    priorityIndex = 0;
                }
                Glue.CollectPending(priority);
            }

            // New text boxes appeared (a menu opened): look at the rest of that screen a moment later.
            if (Glue.ConsumeNewInstanceSignal() && now - lastTriggeredScan >= 1f && nextFast > now + 0.3f)
            {
                nextFast = now + 0.3f;
                lastTriggeredScan = now;
            }

            if (workIndex < work.Count) return; // the previous scan is still being worked through

            if (now >= nextFull)
            {
                nextFull = now + FullScanSeconds;
                nextFast = now + GetScanInterval();
                StartScan(true);
            }
            else if (now >= nextFast)
            {
                nextFast = now + GetScanInterval();
                StartScan(false);
            }
        }

        // Take a snapshot of the text boxes; the work is then spread over several frames.
        private void StartScan(bool includeInactive)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();

            work.Clear();
            workIndex = 0;
            if (includeInactive)
            {
                Glue.RefreshDialogueTexts();      // find the dialogue boxes before reading any text
                Glue.CheckCreditsOncePerScene();  // and load the credits names, if this scene has credits
            }
            FillWork(includeInactive);

            long took = System.Diagnostics.Stopwatch.GetTimestamp() - started;
            Glue.ScanRuns++;
            Glue.ScanFindTicks += took;
            if (took > Glue.ScanFindWorstTicks) Glue.ScanFindWorstTicks = took;
        }

        // FindObjectsOfType sorts every result by instance ID; the unsorted version is much cheaper.
        private void FillWork(bool includeInactive)
        {
            try
            {
                var all = UnityEngine.Object.FindObjectsByType<TMP_Text>(
                    includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude,
                    FindObjectsSortMode.None);
                for (int i = 0; i < all.Length; i++) work.Add(all[i]);
            }
            catch (Exception e)
            {
                if (!findFallbackLogged)
                {
                    findFallbackLogged = true;
                    Plugin.Logger.LogInfo("FindObjectsByType is not available here, using FindObjectsOfType instead: " + e.Message);
                }
                work.Clear();
                var all = UnityEngine.Object.FindObjectsOfType<TMP_Text>(includeInactive);
                for (int i = 0; i < all.Length; i++) work.Add(all[i]);
            }
        }

        private void ProcessOne(TMP_Text current)
        {
            try
            {
                Glue.ScanOne(current);
            }
            catch (Exception e)
            {
                if (++scanItemErrors <= 5)
                    Plugin.Logger.LogWarning("Skipped a text component during the scan: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // Every frame gets a hard time budget and an item cap, so checking text can never cause a visible hitch.
        private void ProcessWork()
        {
            if (priorityIndex >= priority.Count && workIndex >= work.Count) return;

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            long budget = (long)(Math.Max(0.1f, Plugin.ScanBudgetMs.Value) * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            int items = 0;
            bool stop = false;

            // Advance before processing, so one bad component can never trap the scan on it.
            while (!stop && priorityIndex < priority.Count)
            {
                ProcessOne(priority[priorityIndex++]);
                if (++items >= MaxItemsPerFrame || System.Diagnostics.Stopwatch.GetTimestamp() - start >= budget) stop = true;
            }

            while (!stop && workIndex < work.Count)
            {
                ProcessOne(work[workIndex++]);
                if (++items >= MaxItemsPerFrame || System.Diagnostics.Stopwatch.GetTimestamp() - start >= budget) stop = true;
            }

            long took = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            Glue.ScanSliceTicks += took;
            if (took > Glue.ScanSliceWorstTicks) Glue.ScanSliceWorstTicks = took;

            if (priorityIndex >= priority.Count)
            {
                priority.Clear();
                priorityIndex = 0;
            }
            if (workIndex >= work.Count)
            {
                work.Clear();
                workIndex = 0;
            }
        }

        // One line in the log per minute: where the mod spent its time. If a stutter remains, this shows why.
        private void ReportPerformance(float now)
        {
            if (now < nextPerf) return;
            nextPerf = now + 60f;

            if (Plugin.PerfLog.Value && (Glue.HookCalls > 0 || Glue.ScanRuns > 0))
            {
                double msPerTick = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double hookAvgUs = Glue.HookCalls > 0 ? Glue.HookTicks * msPerTick * 1000.0 / Glue.HookCalls : 0.0;
                double findAvg = Glue.ScanRuns > 0 ? Glue.ScanFindTicks * msPerTick / Glue.ScanRuns : 0.0;

                Plugin.Logger.LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "[performance, last minute] text hooks: {0} (avg {1:F1} us, worst {2:F2} ms) | scans: {3} (finding text boxes avg {4:F2} ms, worst {5:F2} ms; " +
                    "checking text worst {6:F2} ms in one frame, {7:F0} ms in total) | waiting for translation: {8} | known text boxes: {9} | {10}",
                    Glue.HookCalls, hookAvgUs, Glue.HookWorstTicks * msPerTick,
                    Glue.ScanRuns, findAvg, Glue.ScanFindWorstTicks * msPerTick,
                    Glue.ScanSliceWorstTicks * msPerTick, Glue.ScanSliceTicks * msPerTick,
                    Glue.PendingCount, Glue.KindCacheCount, KoreanFont.PrewarmStatus()));
            }

            Glue.ResetCounters();
        }
    }
}
