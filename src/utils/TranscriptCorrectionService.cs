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
        private readonly List<TranscriptCorrectionRule> sessionRules = new();

        public TranscriptCorrectionService(string? persistentPath = null)
        {
            this.persistentPath = persistentPath;
            LoadPersistentRules();
        }

        public void ResetSession()
        {
            lock (syncRoot)
                sessionRules.Clear();
        }

        public int CountMatches(string text, string find)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(find))
                return 0;

            return CreatePattern(find).Matches(text).Count;
        }

        public void AddRule(string find, string replacement, bool remember)
        {
            string normalizedFind = find.Trim();
            if (normalizedFind.Length == 0)
                throw new ArgumentException("Text to find is required.", nameof(find));

            var rule = new TranscriptCorrectionRule(normalizedFind, replacement ?? string.Empty);
            lock (syncRoot)
            {
                List<TranscriptCorrectionRule> target =
                    remember ? persistentRules : sessionRules;
                List<TranscriptCorrectionRule> persistentBackup =
                    remember ? new List<TranscriptCorrectionRule>(persistentRules) : new();
                List<TranscriptCorrectionRule> sessionBackup =
                    remember ? new List<TranscriptCorrectionRule>(sessionRules) : new();
                RemoveRule(target, normalizedFind);
                target.Add(rule);

                if (remember)
                {
                    RemoveRule(sessionRules, normalizedFind);
                    try
                    {
                        SavePersistentRules();
                    }
                    catch
                    {
                        persistentRules.Clear();
                        persistentRules.AddRange(persistentBackup);
                        sessionRules.Clear();
                        sessionRules.AddRange(sessionBackup);
                        throw;
                    }
                }
            }
        }

        public string Apply(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text ?? string.Empty;

            List<TranscriptCorrectionRule> rules;
            lock (syncRoot)
            {
                var byFind = new Dictionary<string, TranscriptCorrectionRule>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (TranscriptCorrectionRule rule in persistentRules)
                    byFind[rule.Find] = rule;
                foreach (TranscriptCorrectionRule rule in sessionRules)
                    byFind[rule.Find] = rule;
                rules = byFind.Values
                    .OrderByDescending(rule => rule.Find.Length)
                    .ToList();
            }

            string result = text;
            foreach (TranscriptCorrectionRule rule in rules)
            {
                Regex pattern = CreatePattern(rule.Find);
                result = pattern.Replace(result, _ => rule.Replace);
            }
            return result;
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
    }

    public sealed record TranscriptCorrectionRule(string Find, string Replace);
}
