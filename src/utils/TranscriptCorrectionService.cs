using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LiveCaptionsTranscriber.utils
{
    public sealed class TranscriptCorrectionService
    {
        private readonly object syncRoot = new();
        private readonly string? persistentPath;
        private readonly List<TranscriptCorrectionRule> persistentRules = new();
        private readonly List<ScopedTranscriptCorrectionRule> activeRules = new();

        public TranscriptCorrectionService(string? persistentPath = null)
        {
            this.persistentPath = persistentPath;
            LoadPersistentRules();
            BeginSession();
        }

        public void BeginSession()
        {
            lock (syncRoot)
            {
                activeRules.Clear();
                activeRules.AddRange(persistentRules.Select(
                    rule => new ScopedTranscriptCorrectionRule(rule, 0)));
            }
        }

        public void ResetSession() => BeginSession();

        public int CountMatches(string text, string find)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(find))
                return 0;

            return CreatePattern(find).Matches(text).Count;
        }

        public void AddRule(string find, string replacement, bool remember)
        {
            if (remember)
            {
                AddVocabularyRule(find, replacement, 0);
                return;
            }

            string normalizedFind = find.Trim();
            if (normalizedFind.Length == 0)
                throw new ArgumentException("Text to find is required.", nameof(find));

            var rule = new TranscriptCorrectionRule(normalizedFind, replacement ?? string.Empty);
            lock (syncRoot)
            {
                RemoveActiveRule(normalizedFind);
                activeRules.Add(new ScopedTranscriptCorrectionRule(rule, 0));
            }
        }

        public void AddVocabularyRule(
            string find,
            string replacement,
            int applyFromIndex)
        {
            string normalizedFind = find.Trim();
            if (normalizedFind.Length == 0)
                throw new ArgumentException("Text to find is required.", nameof(find));

            var rule = new TranscriptCorrectionRule(
                normalizedFind,
                replacement ?? string.Empty);
            lock (syncRoot)
            {
                var persistentBackup = new List<TranscriptCorrectionRule>(persistentRules);
                var activeBackup = new List<ScopedTranscriptCorrectionRule>(activeRules);
                RemoveRule(persistentRules, normalizedFind);
                persistentRules.Add(rule);
                RemoveActiveRule(normalizedFind);
                activeRules.Add(new ScopedTranscriptCorrectionRule(
                    rule,
                    Math.Max(0, applyFromIndex)));
                try
                {
                    SavePersistentRules();
                }
                catch
                {
                    persistentRules.Clear();
                    persistentRules.AddRange(persistentBackup);
                    activeRules.Clear();
                    activeRules.AddRange(activeBackup);
                    throw;
                }
            }
        }

        public string Apply(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text ?? string.Empty;

            List<ScopedTranscriptCorrectionRule> rules;
            lock (syncRoot)
            {
                var byFind = new Dictionary<string, ScopedTranscriptCorrectionRule>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (ScopedTranscriptCorrectionRule rule in activeRules)
                    byFind[rule.Rule.Find] = rule;
                rules = byFind.Values
                    .OrderByDescending(rule => rule.Rule.Find.Length)
                    .ToList();
            }

            string result = text;
            foreach (ScopedTranscriptCorrectionRule scopedRule in rules)
            {
                int start = Math.Min(scopedRule.ApplyFromIndex, result.Length);
                Regex pattern = CreatePattern(scopedRule.Rule.Find);
                string suffix = pattern.Replace(
                    result[start..],
                    _ => scopedRule.Rule.Replace);
                result = result[..start] + suffix;
            }
            return result;
        }

        public string ReplaceAll(
            string text,
            string find,
            string replacement,
            out int replacementCount)
        {
            if (string.IsNullOrWhiteSpace(find))
            {
                replacementCount = 0;
                return text;
            }

            Regex pattern = CreatePattern(find);
            replacementCount = pattern.Matches(text).Count;
            return replacementCount == 0
                ? text
                : pattern.Replace(text, _ => replacement ?? string.Empty);
        }

        internal static int MapReplacementPosition(string text, string find, string replacement, int position)
        {
            if (string.IsNullOrWhiteSpace(find))
                return position;

            int shift = 0;
            foreach (Match match in CreatePattern(find).Matches(text))
            {
                if (position <= match.Index)
                    break;
                if (position < match.Index + match.Length)
                    return match.Index + shift + Math.Min(position - match.Index, replacement.Length);
                shift += replacement.Length - match.Length;
            }

            return position + shift;
        }

        internal static int MapChangedPosition(string before, string after, int position)
        {
            int commonPrefix = 0;
            while (commonPrefix < Math.Min(before.Length, after.Length) &&
                before[commonPrefix] == after[commonPrefix])
                commonPrefix++;
            if (position <= commonPrefix)
                return position;

            int beforeEnd = before.Length;
            int afterEnd = after.Length;
            while (beforeEnd > commonPrefix && afterEnd > commonPrefix &&
                before[beforeEnd - 1] == after[afterEnd - 1])
            {
                beforeEnd--;
                afterEnd--;
            }

            return position >= beforeEnd ? afterEnd + position - beforeEnd : Math.Min(position, afterEnd);
        }

        private void LoadPersistentRules()
        {
            if (string.IsNullOrWhiteSpace(persistentPath) || !File.Exists(persistentPath))
                return;

            try
            {
                string json = File.ReadAllText(persistentPath, Encoding.UTF8);
                List<TranscriptCorrectionRule>? loaded =
                    JsonSerializer.Deserialize<List<TranscriptCorrectionRule>>(json);
                if (loaded == null)
                    return;

                foreach (TranscriptCorrectionRule rule in loaded)
                {
                    if (string.IsNullOrWhiteSpace(rule.Find))
                        continue;
                    RemoveRule(persistentRules, rule.Find);
                    persistentRules.Add(new TranscriptCorrectionRule(
                        rule.Find.Trim(),
                        rule.Replace ?? string.Empty));
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(
                    $"[WARNING] Unable to load transcript corrections: {exception.Message}");
            }
        }

        private void SavePersistentRules()
        {
            if (string.IsNullOrWhiteSpace(persistentPath))
                return;

            string? directory = Path.GetDirectoryName(persistentPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            string temporaryPath = persistentPath + ".tmp";
            string json = JsonSerializer.Serialize(
                persistentRules,
                new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(temporaryPath, json, new UTF8Encoding(false));
            File.Move(temporaryPath, persistentPath, true);
        }

        private static Regex CreatePattern(string find)
        {
            string escaped = Regex.Escape(find.Trim());
            return new Regex(
                $@"(?<![\p{{L}}\p{{N}}_]){escaped}(?![\p{{L}}\p{{N}}_])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private static void RemoveRule(
            List<TranscriptCorrectionRule> rules,
            string find)
        {
            rules.RemoveAll(rule => string.Equals(
                rule.Find,
                find,
                StringComparison.OrdinalIgnoreCase));
        }

        private void RemoveActiveRule(string find)
        {
            activeRules.RemoveAll(rule => string.Equals(
                rule.Rule.Find,
                find,
                StringComparison.OrdinalIgnoreCase));
        }
    }

    public sealed record TranscriptCorrectionRule(string Find, string Replace);
    public sealed record ScopedTranscriptCorrectionRule(
        TranscriptCorrectionRule Rule,
        int ApplyFromIndex);
}
