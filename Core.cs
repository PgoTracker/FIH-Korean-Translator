using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

// Translation logic. Nothing in this file touches Unity, so it can be tested on its own.
namespace KoreanTranslatorMod
{
    internal static class Settings
    {
        internal static volatile bool Enabled = true;
        internal static volatile bool Online = true;
        internal static volatile bool LogUntranslated = true;
        // Translate English words that sit inside text that already contains Korean. Off by default so the game's
        // own Korean (and names embedded in Korean sentences) is never modified.
        internal static volatile bool TranslateMixedText = false;
        internal static int OnlineMinWords = 2;
        internal static string DataDir = ".";
        internal static readonly HashSet<string> NeverTranslate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal static Action<string> Info = Ignore;
        internal static Action<string> Warn = Ignore;

        private static void Ignore(string s) { }
    }

    internal static class Hangul
    {
        internal static bool Has(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (IsChar(s[i])) return true;
            return false;
        }

        internal static bool IsChar(char c)
        {
            return (c >= '\uAC00' && c <= '\uD7A3') ||
                   (c >= '\u1100' && c <= '\u11FF') ||
                   (c >= '\u3130' && c <= '\u318F');
        }
    }

    internal static class TextEngine
    {
        private class Piece
        {
            public string Text;
            public bool IsTag;
        }

        // English -> Korean, from translations.txt and custom_translations.txt (case-insensitive).
        private static Dictionary<string, string> dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Machine translations (key = text with numbers masked). Filled by the background worker.
        private static readonly ConcurrentDictionary<string, string> auto = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        // Final answers for exact strings, so repeated text costs one lookup. Main thread only.
        // Two caches, because the same text can be answered differently for a UI label and for other text.
        private static readonly Dictionary<string, string> cacheOther = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> cacheTrusted = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> cacheCredits = new Dictionary<string, string>(StringComparer.Ordinal);

        // Names of real people (credits, names the game marks as "do not localize"). Matched as a WHOLE string only,
        // so a name that is also a common word ("Will") can never break ordinary sentences.
        private static readonly HashSet<string> protectedExact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // True when the last Translate call returned nothing only because a machine translation is still on its way.
        // Lets the plugin re-check just those text boxes when the answer arrives. Main thread only.
        internal static bool LastResultPending;

        // True while credits / end-screen text is being translated: dictionary only, no machine translation.
        // Main thread only.
        private static bool dictionaryOnly;

        private static readonly HashSet<string> seenUntranslated = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> pendingUntranslated = new List<string>();
        private static readonly object fileLock = new object();
        private static int autoCachePersistedEntries;
        private static int untranslatedPersistedEntries;
        private static long autoSequenceCounter;
        private static long nextAutoCacheCompactionAttempt;
        private static readonly ConcurrentDictionary<string, long> autoSequence = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        private static bool autoCacheCompactErrorLogged;
        private static bool autoCacheWriteLimitLogged;
        private static bool untranslatedWriteLimitLogged;
        private static bool autoCacheWriteErrorLogged;
        private static bool untranslatedWriteErrorLogged;
        private static bool autoCacheMemoryLimitLogged;

        private sealed class NewestFirstComparer : IComparer<AutoCacheRecord>
        {
            public int Compare(AutoCacheRecord x, AutoCacheRecord y) { return y.Sequence.CompareTo(x.Sequence); }
        }

        private sealed class OldestFirstComparer : IComparer<AutoCacheRecord>
        {
            public int Compare(AutoCacheRecord x, AutoCacheRecord y) { return x.Sequence.CompareTo(y.Sequence); }
        }

        private sealed class AutoCacheRecord
        {
            internal string Line;
            internal long Sequence;
            internal int Utf8Bytes;
        }

        // Set when a new machine translation arrives, so the text on screen gets refreshed.
        internal static volatile bool RescanRequested;

        // Dictionary keys that are speaker names; only used where the text is trusted game text.
        private static readonly HashSet<string> speakerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static int DictionarySize { get { return dict.Count; } }
        internal static int AutoCacheSize { get { return auto.Count; } }

        // ---------- loading ----------

        private static string Escape(string s)
        {
            return s.Replace("\\", "\\\\").Replace("\r", "").Replace("\n", "\\n").Replace("\t", "\\t");
        }

        private static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length)
                {
                    char n = s[i + 1];
                    if (n == 'n') { sb.Append('\n'); i++; continue; }
                    if (n == 't') { sb.Append('\t'); i++; continue; }
                    if (n == '\\') { sb.Append('\\'); i++; continue; }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        // Each line is: English text <TAB> Korean text. Lines starting with # are comments.
        internal static int LoadDictionary(string text)
        {
            int count = 0;
            bool inSpeakerSection = false;
            string[] lines = text.TrimStart('\uFEFF').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                if (line.Length == 0) continue;
                if (line[0] == '#')
                {
                    // Speaker names ("Carl", "Greg") are also ordinary player names, so they are only
                    // used for the game's own dialogue boxes. The dictionary marks that section.
                    if (line.StartsWith("# @speaker-names", StringComparison.Ordinal)) inSpeakerSection = true;
                    else if (line.StartsWith("# @end-speaker-names", StringComparison.Ordinal)) inSpeakerSection = false;
                    continue;
                }

                int tab = line.IndexOf('\t');
                if (tab <= 0) continue;

                string key = Unescape(line.Substring(0, tab)).Trim();
                string val = Unescape(line.Substring(tab + 1));
                if (key.Length == 0 || val.Length == 0) continue;

                dict[key] = val;
                // An entry outside the marked section (for example in custom_translations.txt) applies everywhere.
                if (inSpeakerSection) speakerNames.Add(key); else speakerNames.Remove(key);
                count++;
            }
            cacheOther.Clear();
            cacheTrusted.Clear();
            cacheCredits.Clear();
            return count;
        }

        private const int MaxLoadedCacheEntries = 100000;
        private const int MaxCacheLineLength = 4096;
        private const long MaxCacheFileBytes = 64L * 1024L * 1024L;

        // Stream cache files and put hard limits on startup work/memory use. Cache files are
        // append-only, so a damaged or unexpectedly large file must not stall startup.
        internal static void LoadAutoCache(string path)
        {
            autoCachePersistedEntries = 0;
            if (!File.Exists(path)) return;
            if (new FileInfo(path).Length > MaxCacheFileBytes)
            {
                Settings.Warn("auto_cache.txt exceeds 64 MiB; it was skipped to protect startup memory.");
                return;
            }
            int loaded = 0;
            int linesRead = 0;
            using (var reader = new StreamReader(path, Encoding.UTF8, true))
            {
                string line;
                while (loaded < MaxLoadedCacheEntries && linesRead < MaxLoadedCacheEntries * 2 && (line = reader.ReadLine()) != null)
                {
                    linesRead++;
                    if (line.Length == 0 || line.Length > MaxCacheLineLength) continue;
                    int tab = line.IndexOf('\t');
                    if (tab <= 0) continue;
                    string key = Unescape(line.Substring(0, tab));
                    string val = Unescape(line.Substring(tab + 1));
                    if (key.Length > 0 && val.Length > 0)
                    {
                        auto[key] = val;
                        autoSequence[key] = Interlocked.Increment(ref autoSequenceCounter);
                        loaded++;
                    }
                }
            }
            autoCachePersistedEntries = (linesRead >= MaxLoadedCacheEntries * 2)
                ? MaxLoadedCacheEntries : loaded;
            if (loaded >= MaxLoadedCacheEntries || linesRead >= MaxLoadedCacheEntries * 2)
                Settings.Warn("auto_cache.txt reached the startup safety limit; remaining entries were skipped.");
        }

        internal static void LoadSeenUntranslated(string path)
        {
            untranslatedPersistedEntries = 0;
            if (!File.Exists(path)) return;
            if (new FileInfo(path).Length > MaxCacheFileBytes)
            {
                Settings.Warn("untranslated.txt exceeds 64 MiB; it was skipped to protect startup memory.");
                return;
            }
            int loaded = 0;
            using (var reader = new StreamReader(path, Encoding.UTF8, true))
            {
                string line;
                while (loaded < MaxLoadedCacheEntries && (line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0 || line.Length > MaxCacheLineLength) continue;
                    seenUntranslated.Add(Unescape(line));
                    loaded++;
                }
            }
            untranslatedPersistedEntries = loaded;
            if (loaded >= MaxLoadedCacheEntries)
                Settings.Warn("untranslated.txt reached the startup safety limit; remaining entries were skipped.");
        }

        // Called by the background worker when a machine translation arrives.
        internal static void StoreAuto(string key, string value)
        {
            string existingValue;
            if (!auto.TryGetValue(key, out existingValue) && auto.Count >= MaxLoadedCacheEntries)
            {
                if (!autoCacheMemoryLimitLogged)
                {
                    autoCacheMemoryLimitLogged = true;
                    Settings.Warn("The in-memory translation cache reached 100,000 entries; new unique translations will be skipped for this session.");
                }
                RescanRequested = true;
                return;
            }

            auto[key] = value;
            autoSequence[key] = Interlocked.Increment(ref autoSequenceCounter);
            try
            {
                string path = Path.Combine(Settings.DataDir, "auto_cache.txt");
                string entry = Escape(key) + "\t" + Escape(value) + "\n";
                int entryBytes = Encoding.UTF8.GetByteCount(entry);
                lock (fileLock)
                {
                    long existingBytes = File.Exists(path) ? new FileInfo(path).Length : 0L;
                    bool canAppend = autoCachePersistedEntries < MaxLoadedCacheEntries &&
                                     entry.Length <= MaxCacheLineLength &&
                                     existingBytes + entryBytes <= MaxCacheFileBytes;
                    bool compacted = false;

                    // Compact only when required. If compaction fails or the compacted file
                    // remains at its limit, wait before attempting again to avoid expensive
                    // repeated rewrites for every subsequent translation.
                    long now = Environment.TickCount64;
                    if (!canAppend && now >= Interlocked.Read(ref nextAutoCacheCompactionAttempt))
                    {
                        compacted = CompactAutoCache(path);
                        now = Environment.TickCount64;
                        if (compacted)
                        {
                            autoCacheWriteLimitLogged = false;
                            existingBytes = File.Exists(path) ? new FileInfo(path).Length : 0L;
                            canAppend = autoCachePersistedEntries < MaxLoadedCacheEntries &&
                                        entry.Length <= MaxCacheLineLength &&
                                        existingBytes + entryBytes <= MaxCacheFileBytes;
                            if (!canAppend)
                                Interlocked.Exchange(ref nextAutoCacheCompactionAttempt, now + 60000L);
                            else
                                Interlocked.Exchange(ref nextAutoCacheCompactionAttempt, 0L);
                        }
                        else
                        {
                            Interlocked.Exchange(ref nextAutoCacheCompactionAttempt, now + 60000L);
                        }
                    }

                    // A successful compaction writes the full current in-memory cache, including
                    // this just-arrived value, so don't append a duplicate copy of it afterward.
                    if (!compacted && canAppend)
                    {
                        File.AppendAllText(path, entry, Encoding.UTF8);
                        autoCachePersistedEntries++;
                    }
                    else if (!compacted && !autoCacheWriteLimitLogged)
                    {
                        autoCacheWriteLimitLogged = true;
                        Settings.Warn("auto_cache.txt reached its persistence limit; new translations remain cached for this session only.");
                    }
                }
            }
            catch (Exception e)
            {
                if (!autoCacheWriteErrorLogged)
                {
                    autoCacheWriteErrorLogged = true;
                    Settings.Warn("Could not write auto_cache.txt: " + e.Message);
                }
            }
            RescanRequested = true;
        }

        // Rewrites the append-only cache as one entry per key, retaining the most recently
        // updated translations first when entry/byte limits require dropping older items.
        // The temporary file is written beside the cache and replaces it only after a full flush.
        private static bool CompactAutoCache(string path)
        {
            string tempPath = path + ".tmp";
            string backupPath = path + ".bak";
            try
            {
                var records = new List<AutoCacheRecord>(auto.Count);
                foreach (KeyValuePair<string, string> pair in auto)
                {
                    string line = Escape(pair.Key) + "\t" + Escape(pair.Value) + "\n";
                    if (line.Length > MaxCacheLineLength) continue;
                    int bytes = Encoding.UTF8.GetByteCount(line);
                    if (bytes > MaxCacheFileBytes) continue;

                    long sequence;
                    if (!autoSequence.TryGetValue(pair.Key, out sequence)) sequence = 0L;
                    records.Add(new AutoCacheRecord { Line = line, Sequence = sequence, Utf8Bytes = bytes });
                }

                records.Sort(new NewestFirstComparer());
                var selected = new List<AutoCacheRecord>(Math.Min(records.Count, MaxLoadedCacheEntries));
                long totalBytes = 0L;
                for (int i = 0; i < records.Count && selected.Count < MaxLoadedCacheEntries; i++)
                {
                    AutoCacheRecord record = records[i];
                    if (totalBytes + record.Utf8Bytes > MaxCacheFileBytes) continue;
                    selected.Add(record);
                    totalBytes += record.Utf8Bytes;
                }

                // Write older retained entries first for deterministic ordering; every key is unique.
                selected.Sort(new OldestFirstComparer());
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    for (int i = 0; i < selected.Count; i++) writer.Write(selected[i].Line);
                    writer.Flush();
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    // Rotate a single recovery copy first. The main cache remains untouched if
                    // copying or replacement fails; the completed temp file is never exposed
                    // as the live cache until it has been fully flushed.
                    if (File.Exists(backupPath)) File.Delete(backupPath);
                    File.Copy(path, backupPath, false);
                    try
                    {
                        File.Replace(tempPath, path, null, true);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        File.Move(tempPath, path, true);
                    }
                    catch (IOException)
                    {
                        // Some filesystems do not support atomic replace. The old file has
                        // already been copied to .bak, so an overwrite move is a safe fallback.
                        File.Move(tempPath, path, true);
                    }
                }
                else
                {
                    File.Move(tempPath, path);
                }

                autoCachePersistedEntries = selected.Count;
                autoCacheWriteLimitLogged = false;
                if (File.Exists(tempPath)) File.Delete(tempPath);
                return true;
            }
            catch (Exception e)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (Exception) { }

                if (!autoCacheCompactErrorLogged)
                {
                    autoCacheCompactErrorLogged = true;
                    Settings.Warn("Could not compact auto_cache.txt; the existing cache was left in place where possible: " + e.Message);
                }
                return false;
            }
        }

        private static volatile bool untranslatedFlushRunning;

        // Runs on a pool thread, so disk or antivirus delays can never stall a frame.
        // This is the same size and entry-count protection as before, applied to the batch it was handed.
        private static void FlushBatchCallback(object state)
        {
            List<string> batch = (List<string>)state;
            try
            {
                string path = Path.Combine(Settings.DataDir, "untranslated.txt");
                lock (fileLock)
                {
                    long existingBytes = File.Exists(path) ? new FileInfo(path).Length : 0L;
                    var toWrite = new List<string>();
                    int bytes = 0;
                    for (int i = 0; i < batch.Count &&
                                    untranslatedPersistedEntries + toWrite.Count < MaxLoadedCacheEntries; i++)
                    {
                        string entry = batch[i];
                        int entryBytes = Encoding.UTF8.GetByteCount(entry) + 1;
                        if (existingBytes + bytes + entryBytes > MaxCacheFileBytes) break;
                        toWrite.Add(entry);
                        bytes += entryBytes;
                    }

                    if (toWrite.Count > 0)
                    {
                        File.AppendAllText(path, string.Join("\n", toWrite) + "\n", Encoding.UTF8);
                        untranslatedPersistedEntries += toWrite.Count;
                    }

                    if (toWrite.Count < batch.Count && !untranslatedWriteLimitLogged)
                    {
                        untranslatedWriteLimitLogged = true;
                        Settings.Warn("untranslated.txt reached its persistence limit; remaining entries will not be saved.");
                    }
                }
            }
            catch (Exception e)
            {
                if (!untranslatedWriteErrorLogged)
                {
                    untranslatedWriteErrorLogged = true;
                    Settings.Warn("Could not write untranslated.txt: " + e.Message);
                }
            }
            finally
            {
                untranslatedFlushRunning = false;
            }
        }

        private static void NoopCallback(object state) { }

        // Starts .NET's thread pool at plugin load, so the first log write in the middle of the game
        // does not pay the one-time start-up cost on a frame.
        internal static void WarmUpBackgroundWork()
        {
            try { ThreadPool.QueueUserWorkItem(NoopCallback); }
            catch (Exception) { }
        }

        internal static void FlushUntranslated()
        {
            if (pendingUntranslated.Count == 0 || untranslatedFlushRunning) return;

            var batch = new List<string>(pendingUntranslated);
            pendingUntranslated.Clear();
            untranslatedFlushRunning = true;
            try { ThreadPool.QueueUserWorkItem(FlushBatchCallback, batch); }
            catch (Exception) { untranslatedFlushRunning = false; }
        }

        // ---------- translating ----------

        // Adds names that must never be translated. Returns how many were new.
        internal static int SetProtectedNames(IEnumerable<string> names)
        {
            int added = 0;
            foreach (string raw in names)
            {
                if (raw == null) continue;
                string n = raw.Trim();
                if (n.Length == 0 || n.Length > 120) continue;
                if (protectedExact.Add(n)) added++;
            }
            if (added > 0)
            {
                // Earlier answers may have translated one of these names.
                cacheOther.Clear();
                cacheTrusted.Clear();
                cacheCredits.Clear();
            }
            return added;
        }

        internal static int ProtectedNameCount { get { return protectedExact.Count; } }

        // Every distinct Korean syllable used by the dictionary, in order of first use (menus come first).
        internal static string CollectKoreanCharacters()
        {
            var seen = new HashSet<char>();
            var sb = new StringBuilder();
            foreach (string value in dict.Values)
            {
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    if (c >= '\uAC00' && c <= '\uD7A3' && seen.Add(c)) sb.Append(c);
                }
            }
            return sb.ToString();
        }

        // Credits and end-screen text: the official role and header translations apply, but nothing is guessed,
        // nothing goes to machine translation, and speaker-name entries are never used.
        internal static string TranslateCredits(string s)
        {
            if (!Settings.Enabled || string.IsNullOrEmpty(s) || s.Length > 1500) return null;

            LastResultPending = false;
            string hit;
            if (cacheCredits.TryGetValue(s, out hit)) return hit.Length == 0 ? null : hit;

            string result;
            bool final;
            dictionaryOnly = true;
            try { Compute(s, false, out result, out final); }
            finally { dictionaryOnly = false; }

            if (final)
            {
                if (cacheCredits.Count > 20000) cacheCredits.Clear();
                cacheCredits[s] = result == null ? "" : result;
            }
            return result;
        }

        // Returns the Korean text, or null when the string should stay as it is.
        // trusted = the text comes from one of the game's localized UI labels (never a player name).
        internal static string Translate(string s, bool trusted)
        {
            if (!Settings.Enabled || string.IsNullOrEmpty(s) || s.Length > 1500) return null;

            Dictionary<string, string> cache = trusted ? cacheTrusted : cacheOther;

            LastResultPending = false;
            string hit;
            if (cache.TryGetValue(s, out hit)) return hit.Length == 0 ? null : hit;

            string result;
            bool final;
            Compute(s, trusted, out result, out final);
            LastResultPending = result == null && !final;

            // Only remember answers that cannot change later (a pending machine translation can).
            if (final)
            {
                if (cache.Count > 20000) cache.Clear();
                cache[s] = result == null ? "" : result;
            }
            return result;
        }

        private static void Compute(string s, bool trusted, out string result, out bool final)
        {
            result = null;
            final = true;

            // Do not reject an entire multi-line or delimited string just because one
            // fragment already contains Korean. Each fragment is handled independently.
            if (!HasLatinWord(s)) return;
            if (protectedExact.Count > 0 && protectedExact.Contains(s.Trim())) return; // a person's name

            string whole = LookupExact(s.Trim(), trusted);
            if (whole != null && DictionaryPreservesProtectedTerms(s, whole))
            {
                result = KeepOuterWhitespace(s, whole);
                return;
            }

            if (s.IndexOf('<') >= 0)
            {
                ComputeTagged(s, trusted, out result, out final);
                return;
            }

            ComputeFragments(s, trusted, out result, out final);
        }

        // Text with rich-text tags: translate the words between the tags and keep the tags.
        private static void ComputeTagged(string s, bool trusted, out string result, out bool final)
        {
            result = null;
            final = true;

            List<Piece> pieces = SplitTags(s);
            var sb = new StringBuilder(s.Length + 16);
            bool any = false;

            for (int i = 0; i < pieces.Count; i++)
            {
                Piece p = pieces[i];
                if (p.IsTag) { sb.Append(p.Text); continue; }

                string r;
                bool f;
                ComputeFragments(p.Text, trusted, out r, out f);
                if (!f) final = false;

                if (r != null) { any = true; sb.Append(r); }
                else sb.Append(p.Text);
            }

            if (any) result = sb.ToString();
        }

        // Several lines, or parts joined with " - " or " | ": translate each part on its own.
        private static void ComputeFragments(string s, bool trusted, out string result, out bool final)
        {
            result = null;
            final = true;

            List<Piece> parts = SplitFragments(s);
            if (parts.Count <= 1)
            {
                TranslateSegment(s, trusted, out result, out final);
                return;
            }

            var sb = new StringBuilder(s.Length + 16);
            bool any = false;

            for (int i = 0; i < parts.Count; i++)
            {
                Piece p = parts[i];
                if (p.IsTag) { sb.Append(p.Text); continue; }

                string r;
                bool f;
                TranslateSegment(p.Text, trusted, out r, out f);
                if (!f) final = false;

                if (r != null) { any = true; sb.Append(r); }
                else sb.Append(p.Text);
            }

            if (any) result = sb.ToString();
        }

        private static void TranslateSegment(string seg, bool trusted, out string result, out bool final)
        {
            result = null;
            final = true;
            if (!HasLatinWord(seg)) return;
            if (Hangul.Has(seg))
            {
                if (Settings.TranslateMixedText) TranslateMixedScriptSegment(seg, trusted, out result, out final);
                return;
            }

            int a = 0, b = seg.Length;
            while (a < b && char.IsWhiteSpace(seg[a])) a++;
            while (b > a && char.IsWhiteSpace(seg[b - 1])) b--;
            string lead = seg.Substring(0, a);
            string trail = seg.Substring(b);
            string core = seg.Substring(a, b - a);
            if (protectedExact.Count > 0 && protectedExact.Contains(core)) return; // a person's name

            // Preserve curated dictionary translations when they already retain every
            // configured brand/name. Otherwise protect those phrases before translating.
            string exact = LookupExact(core, trusted);
            if (exact != null && DictionaryPreservesProtectedTerms(core, exact))
            {
                result = lead + exact + trail;
                return;
            }

            int protectedAt;
            string protectedTerm;
            if (!FindNextProtectedTerm(core, 0, out protectedAt, out protectedTerm))
            {
                TranslateSegmentCore(seg, trusted, out result, out final);
                return;
            }

            var sb = new StringBuilder(seg.Length + 16);
            bool anyTranslation = false;
            int pos = 0;
            while (FindNextProtectedTerm(core, pos, out protectedAt, out protectedTerm))
            {
                if (protectedAt > pos)
                {
                    string part = core.Substring(pos, protectedAt - pos);
                    string translatedPart;
                    bool partFinal;
                    TranslateSegmentCore(part, trusted, out translatedPart, out partFinal);
                    if (!partFinal) final = false;
                    if (translatedPart != null)
                    {
                        sb.Append(translatedPart);
                        anyTranslation = true;
                    }
                    else sb.Append(part);
                }

                // Preserve the exact spelling/casing that appeared in the game.
                sb.Append(core.Substring(protectedAt, protectedTerm.Length));
                pos = protectedAt + protectedTerm.Length;
            }

            if (pos < core.Length)
            {
                string part = core.Substring(pos);
                string translatedPart;
                bool partFinal;
                TranslateSegmentCore(part, trusted, out translatedPart, out partFinal);
                if (!partFinal) final = false;
                if (translatedPart != null)
                {
                    sb.Append(translatedPart);
                    anyTranslation = true;
                }
                else sb.Append(part);
            }

            // Add whitespace outside the scanned core back unchanged.
            sb.Append(trail);
            if (anyTranslation) result = lead + sb.ToString();
        }

        // Preserve Korean runs exactly while translating adjacent English runs. This
        // handles mixed strings such as "Game Settings 설정" without feeding Korean
        // text to the English-to-Korean service or discarding the English portion.
        private static void TranslateMixedScriptSegment(string seg, bool trusted, out string result, out bool final)
        {
            result = null;
            final = true;
            var sb = new StringBuilder(seg.Length + 16);
            bool anyTranslation = false;
            int start = 0;
            bool hangulRun = Hangul.IsChar(seg[0]);

            for (int i = 1; i <= seg.Length; i++)
            {
                bool atEnd = i == seg.Length;
                bool currentHangul = !atEnd && Hangul.IsChar(seg[i]);
                if (!atEnd && currentHangul == hangulRun) continue;

                string part = seg.Substring(start, i - start);
                if (hangulRun || !HasLatinWord(part))
                {
                    sb.Append(part);
                }
                else
                {
                    string translatedPart;
                    bool partFinal;
                    TranslateSegment(part, trusted, out translatedPart, out partFinal);
                    if (!partFinal) final = false;
                    if (translatedPart != null)
                    {
                        sb.Append(translatedPart);
                        anyTranslation = true;
                    }
                    else sb.Append(part);
                }

                if (!atEnd)
                {
                    start = i;
                    hangulRun = currentHangul;
                }
            }

            if (anyTranslation) result = sb.ToString();
        }

        // Translate one region known not to contain a protected phrase.
        private static void TranslateSegmentCore(string seg, bool trusted, out string result, out bool final)
        {
            result = null;
            final = true;
            if (!HasLatinWord(seg) || Hangul.Has(seg)) return;

            int a = 0, b = seg.Length;
            while (a < b && char.IsWhiteSpace(seg[a])) a++;
            while (b > a && char.IsWhiteSpace(seg[b - 1])) b--;

            string lead = seg.Substring(0, a);
            string trail = seg.Substring(b);
            string core = seg.Substring(a, b - a);
            if (protectedExact.Count > 0 && protectedExact.Contains(core)) return; // a person's name

            string t = LookupExact(core, trusted);
            if (t == null)
            {
                List<string> nums;
                string template = Mask(core, out nums);

                if (nums.Count > 0)
                {
                    t = LookupExact(template, trusted);
                    if (t != null) t = Unmask(t, nums);
                }

                if (t == null)
                {
                    string ko;
                    if (auto.TryGetValue(template, out ko)) t = Unmask(ko, nums);
                    else if (CanOnline(template, trusted))
                    {
                        OnlineWorker.Request(template);
                        // Do not cache a negative result while a request is queued, in-flight,
                        // rate-limited, or waiting for queue capacity. A later scan can retry it.
                        final = false;
                    }
                    else RecordUntranslated(template);
                }
            }

            if (t != null) result = lead + t + trail;
        }

        private static bool IsWordCharacter(char c)
        {
            // Protected names are English terms. Treat adjacent Korean particles as a
            // valid boundary, so e.g. "Discord에서" still preserves the brand spelling.
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                   (c >= '0' && c <= '9') || c == '_';
        }

        private static bool FindNextProtectedTerm(string text, int start, out int foundAt, out string foundTerm)
        {
            foundAt = -1;
            foundTerm = null;
            foreach (string term in Settings.NeverTranslate)
            {
                if (string.IsNullOrWhiteSpace(term)) continue;
                int search = Math.Max(0, start);
                while (search < text.Length)
                {
                    int at = text.IndexOf(term, search, StringComparison.OrdinalIgnoreCase);
                    if (at < 0) break;
                    int after = at + term.Length;
                    bool leftBoundary = at == 0 || !IsWordCharacter(text[at - 1]);
                    bool rightBoundary = after >= text.Length || !IsWordCharacter(text[after]);
                    if (leftBoundary && rightBoundary)
                    {
                        if (foundAt < 0 || at < foundAt || (at == foundAt && term.Length > foundTerm.Length))
                        {
                            foundAt = at;
                            foundTerm = term;
                        }
                        break;
                    }
                    search = at + 1;
                }
            }
            return foundAt >= 0;
        }

        private static bool DictionaryPreservesProtectedTerms(string original, string translated)
        {
            // Compare occurrences, not just presence: "Discord Discord" must not collapse
            // into a dictionary translation that only preserves one occurrence.
            foreach (string term in Settings.NeverTranslate)
            {
                if (string.IsNullOrWhiteSpace(term)) continue;
                if (CountProtectedTermOccurrences(original, term) > CountProtectedTermOccurrences(translated, term))
                    return false;
            }
            return true;
        }

        private static int CountProtectedTermOccurrences(string text, string term)
        {
            int count = 0;
            int search = 0;
            while (search < text.Length)
            {
                int at = text.IndexOf(term, search, StringComparison.OrdinalIgnoreCase);
                if (at < 0) break;
                int after = at + term.Length;
                if ((at == 0 || !IsWordCharacter(text[at - 1])) &&
                    (after >= text.Length || !IsWordCharacter(text[after])))
                {
                    count++;
                    search = after;
                }
                else search = at + 1;
            }
            return count;
        }

        private static string LookupExact(string key, bool trusted)
        {
            if (!trusted && speakerNames.Contains(key)) return null;
            string v;
            return dict.TryGetValue(key, out v) ? v : null;
        }

        private static string KeepOuterWhitespace(string original, string translated)
        {
            int a = 0, b = original.Length;
            while (a < b && char.IsWhiteSpace(original[a])) a++;
            while (b > a && char.IsWhiteSpace(original[b - 1])) b--;
            return original.Substring(0, a) + translated + original.Substring(b);
        }

        private static void RecordUntranslated(string core)
        {
            if (dictionaryOnly || !Settings.LogUntranslated || core.Length < 3 || seenUntranslated.Count >= MaxLoadedCacheEntries) return;
            if (seenUntranslated.Add(core)) pendingUntranslated.Add(Escape(core));
        }

        // ---------- helpers ----------

        // At least two letters in a row, so numbers, timers and symbols are skipped quickly.
        internal static bool HasLatinWord(string s)
        {
            int run = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))
                {
                    if (++run >= 2) return true;
                }
                else run = 0;
            }
            return false;
        }

        // "Score 1,250" -> "Score {0}", so one dictionary entry covers every number.
        internal static string Mask(string core, out List<string> nums)
        {
            nums = new List<string>();
            var sb = new StringBuilder(core.Length);
            int i = 0;
            while (i < core.Length)
            {
                char c = core[i];
                if (c >= '0' && c <= '9')
                {
                    int j = i + 1;
                    while (j < core.Length)
                    {
                        char d = core[j];
                        if (d >= '0' && d <= '9') j++;
                        else if ((d == '.' || d == ',') && j + 1 < core.Length && core[j + 1] >= '0' && core[j + 1] <= '9') j += 2;
                        else break;
                    }
                    nums.Add(core.Substring(i, j - i));
                    sb.Append('{').Append(nums.Count - 1).Append('}');
                    i = j;
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }
            return sb.ToString();
        }

        internal static string Unmask(string text, List<string> nums)
        {
            for (int i = 0; i < nums.Count; i++)
                text = text.Replace("{" + i + "}", nums[i]);
            return text;
        }

        private static int TagLength(string s, int i)
        {
            if (s[i] != '<' || i + 1 >= s.Length) return 0;
            char n = s[i + 1];
            if (!(char.IsLetter(n) || n == '/' || n == '#' || n == '!')) return 0;

            for (int j = i + 1; j < s.Length && j < i + 120; j++)
            {
                if (s[j] == '>') return j - i + 1;
                if (s[j] == '<' || s[j] == '\n') return 0;
            }
            return 0;
        }

        private static List<Piece> SplitTags(string s)
        {
            var list = new List<Piece>();
            var cur = new StringBuilder();
            int i = 0;
            while (i < s.Length)
            {
                int len = s[i] == '<' ? TagLength(s, i) : 0;
                if (len > 0)
                {
                    if (cur.Length > 0) { list.Add(new Piece { Text = cur.ToString(), IsTag = false }); cur.Clear(); }
                    list.Add(new Piece { Text = s.Substring(i, len), IsTag = true });
                    i += len;
                }
                else
                {
                    cur.Append(s[i]);
                    i++;
                }
            }
            if (cur.Length > 0) list.Add(new Piece { Text = cur.ToString(), IsTag = false });
            return list;
        }

        private static bool LooksLikeUsername(string s)
        {
            for (int i = 1; i + 1 < s.Length; i++)
            {
                char p = s[i - 1], c = s[i];
                bool pl = (p >= 'a' && p <= 'z') || (p >= 'A' && p <= 'Z');
                bool cl = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                bool pd = p >= '0' && p <= '9';
                bool cd = c >= '0' && c <= '9';
                if ((pl && cd) || (pd && cl)) return true;                       // abc123 / 123abc
                if (p >= 'a' && p <= 'z' && c >= 'A' && c <= 'Z' && i + 1 < s.Length && s[i + 1] >= 'a' && s[i + 1] <= 'z') return true; // camelCase
            }
            return false;
        }

        private static readonly string[] Delimiters = { "\n", " - ", " | " };

        private static List<Piece> SplitFragments(string s)
        {
            var list = new List<Piece>();
            int pos = 0;
            while (pos < s.Length)
            {
                int bestAt = -1;
                string best = null;
                for (int d = 0; d < Delimiters.Length; d++)
                {
                    int at = s.IndexOf(Delimiters[d], pos, StringComparison.Ordinal);
                    if (at >= 0 && (bestAt < 0 || at < bestAt)) { bestAt = at; best = Delimiters[d]; }
                }

                if (bestAt < 0)
                {
                    list.Add(new Piece { Text = s.Substring(pos), IsTag = false });
                    break;
                }

                if (bestAt > pos) list.Add(new Piece { Text = s.Substring(pos, bestAt - pos), IsTag = false });
                list.Add(new Piece { Text = best, IsTag = true });
                pos = bestAt + best.Length;
            }
            return list;
        }

        // Machine translation for text that has no dictionary entry.
        //  trusted : a real UI label from the game's localization system. Any wording is fine, even one word.
        //  otherwise: text set by code. Only sentence-like text, so player names are left alone.
        internal static bool CanOnline(string template, bool trusted)
        {
            if (dictionaryOnly || !Settings.Online || !OnlineWorker.Started) return false;
            if (auto.Count >= MaxLoadedCacheEntries) return false;
            if (template.Length > 300 || template.Length < 6) return false;
            if (template.IndexOf("://", StringComparison.Ordinal) >= 0 || template.IndexOf('_') >= 0 || template.IndexOf('\\') >= 0) return false;
            if (OnlineWorker.IsRejected(template)) return false;

            int words = 0, letters = 0, lowerWords = 0;
            bool inWord = false;
            bool sentencePunct = false;

            for (int i = 0; i < template.Length; i++)
            {
                char c = template[i];
                bool latin = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                if (latin) letters++;
                if (c == '.' || c == '!' || c == '?' || c == ',' || c == ':' || c == ';') sentencePunct = true;

                if (char.IsWhiteSpace(c)) { inWord = false; continue; }
                if (!inWord)
                {
                    inWord = true;
                    if (latin)
                    {
                        words++;
                        if (!(c >= 'A' && c <= 'Z')) lowerWords++;
                    }
                }
            }

            if (letters < 2 || letters * 2 < template.Length) return false;

            // Every real label of the game is already in the dictionary, so anything that still reaches machine
            // translation (even under a localized label) must look like a sentence, never like a single word or a name.
            if (words < Settings.OnlineMinWords) return false;
            if (letters < 3) return false;

            // Usernames: letters glued to digits, or camelCase inside a word.
            if (LooksLikeUsername(template)) return false;

            // "Cool Guy", "Mary Jane Watson": up to three capitalised words and nothing else looks like a name.
            if (words <= 3 && lowerWords == 0 && !sentencePunct) return false;

            return true;
        }
    }

    // Sends sentences to Google Translate on a background thread and remembers the answers.
    internal static class OnlineWorker
    {
        private static readonly ConcurrentQueue<string> queue = new ConcurrentQueue<string>();
        private static readonly HashSet<string> inflight = new HashSet<string>();
        private static readonly HashSet<string> rejected = new HashSet<string>();
        private static readonly AutoResetEvent wake = new AutoResetEvent(false);

        private static Thread thread;
        private static HttpClient http;
        private static int failures;
        private static int pauseStage;
        private static long pausedUntil;

        internal static bool Started { get { return thread != null; } }

        internal static bool Available
        {
            get { return thread != null && Environment.TickCount64 >= Interlocked.Read(ref pausedUntil); }
        }

        internal static bool IsRejected(string template)
        {
            lock (inflight) return rejected.Contains(template);
        }

        internal static void Start()
        {
            if (thread != null) return;

            http = new HttpClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            http.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0");

            thread = new Thread(Loop) { IsBackground = true, Name = "KoreanTranslator online" };
            thread.Start();
        }

        internal static void Request(string template)
        {
            if (thread == null || !Available || queue.Count > 200) return;

            lock (inflight)
            {
                if (rejected.Contains(template) || !inflight.Add(template)) return;
            }
            queue.Enqueue(template);
            wake.Set();
        }

        private static void Loop()
        {
            while (true)
            {
                // Do not drain and discard queued translations during a cooldown. Let
                // the cooldown expire, then resume work at a deliberately conservative rate.
                long paused = Interlocked.Read(ref pausedUntil);
                long now = Environment.TickCount64;
                if (now < paused)
                {
                    int waitMs = (int)Math.Max(100L, Math.Min(1000L, paused - now));
                    Thread.Sleep(waitMs);
                    continue;
                }

                string template;
                if (!queue.TryDequeue(out template))
                {
                    wake.WaitOne(1000);
                    continue;
                }

                Process(template);
                Thread.Sleep(750); // reduce the chance of triggering HTTP 429 rate limits
            }
        }

        private static void Process(string template)
        {
            try
            {
                if (Environment.TickCount64 < Interlocked.Read(ref pausedUntil)) return; // retried by later scans

                string ko = Fetch(template);
                if (string.IsNullOrWhiteSpace(ko)) { Failed("empty response"); return; }
                failures = 0;
                pauseStage = 0;

                ko = FixPlaceholders(template, ko);
                if (!PlaceholdersIntact(template, ko))
                {
                    lock (inflight) rejected.Add(template);
                    Settings.Warn("Skipped a machine translation that lost its number markers: " + template);
                    return;
                }

                TextEngine.StoreAuto(template, ko);
            }
            catch (Exception e) { Failed(e.Message); }
            finally
            {
                lock (inflight) inflight.Remove(template);
            }
        }

        private static void Failed(string why)
        {
            failures++;
            if (failures == 1) Settings.Warn("Online translation problem: " + why);
            if (failures >= 5)
            {
                failures = 0;
                int delaySeconds = pauseStage == 0 ? 60 : pauseStage == 1 ? 120 : pauseStage == 2 ? 240 : 300;
                if (pauseStage < 3) pauseStage++;
                Interlocked.Exchange(ref pausedUntil, Environment.TickCount64 + delaySeconds * 1000L);
                Settings.Warn("Online translation paused for " + delaySeconds + " seconds after repeated failures.");
            }
        }

        private static string Fetch(string text)
        {
            string url = "https://translate.googleapis.com/translate_a/single?client=gtx&sl=en&tl=ko&dt=t&q=" + Uri.EscapeDataString(text);
            string json = http.GetStringAsync(url).GetAwaiter().GetResult();
            return ParseGoogle(json);
        }

        // The reply looks like [[["korean","english",...],["korean 2","english 2",...]],...]
        internal static string ParseGoogle(string json)
        {
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0) return null;

                JsonElement segments = root[0];
                if (segments.ValueKind != JsonValueKind.Array) return null;

                var sb = new StringBuilder();
                foreach (JsonElement seg in segments.EnumerateArray())
                {
                    if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg[0].ValueKind == JsonValueKind.String)
                        sb.Append(seg[0].GetString());
                }
                return sb.Length == 0 ? null : sb.ToString();
            }
        }

        private static readonly Regex NumericPlaceholderRegex = new Regex(@"\{\s*([0-9]+)\s*\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static Dictionary<string, int> CountPlaceholders(string text)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(text)) return counts;
            MatchCollection matches = NumericPlaceholderRegex.Matches(text);
            foreach (Match match in matches)
            {
                string index = match.Groups[1].Value;
                int count;
                counts.TryGetValue(index, out count);
                counts[index] = count + 1;
            }
            return counts;
        }

        // Google sometimes turns "{0}" into "{ 0 }". Normalize only numeric placeholders
        // present in the source template; validation below rejects lost, added, or duplicated tokens.
        internal static string FixPlaceholders(string template, string ko)
        {
            if (string.IsNullOrEmpty(ko)) return ko;
            Dictionary<string, int> expected = CountPlaceholders(template);
            MatchCollection matches = NumericPlaceholderRegex.Matches(ko);
            if (matches.Count == 0) return ko;

            // Use an explicit loop instead of a MatchEvaluator lambda. This avoids emitting
            // nullable metadata for the synthesized lambda method in some build/reference setups.
            var sb = new StringBuilder(ko.Length);
            int copiedThrough = 0;
            foreach (Match match in matches)
            {
                sb.Append(ko, copiedThrough, match.Index - copiedThrough);
                string index = match.Groups[1].Value;
                if (expected.ContainsKey(index))
                    sb.Append('{').Append(index).Append('}');
                else
                    sb.Append(match.Value);
                copiedThrough = match.Index + match.Length;
            }
            sb.Append(ko, copiedThrough, ko.Length - copiedThrough);
            return sb.ToString();
        }

        // Every numeric placeholder must survive exactly the same number of times. Checking only
        // presence was insufficient: it accepted duplicates and stopped at gaps such as {0}, {2}.
        internal static bool PlaceholdersIntact(string template, string ko)
        {
            Dictionary<string, int> expected = CountPlaceholders(template);
            Dictionary<string, int> actual = CountPlaceholders(ko);
            if (expected.Count != actual.Count) return false;
            foreach (KeyValuePair<string, int> pair in expected)
            {
                int count;
                if (!actual.TryGetValue(pair.Key, out count) || count != pair.Value) return false;
            }
            return true;
        }
    }
}
