using System.Text;
using System.Text.RegularExpressions;

namespace LiveCaptionsTranscriber.utils
{
    public sealed partial class TranscriptAssembler
    {
        private const int MinimumAnchorCharacters = 12;
        private const int MaximumLeadingAnchorDrift = 8;

        private string document = string.Empty;
        private string previousWindow = string.Empty;
        private int windowStart;
        private int committedLength;
        private bool appendNextWindow;
        private string ignoredPreviousWindow = string.Empty;
        private int ignoredBoundary;
        private bool ignoredWindowActive;

        public TranscriptAssembler()
        {
        }

        public string FullText => document;
        public string CommittedText => document[..Math.Min(committedLength, document.Length)].Trim();
        public string PendingText => document[Math.Min(committedLength, document.Length)..].Trim();

        public TranscriptUpdate Apply(string snapshot)
        {
            string currentWindow = Normalize(snapshot);
            if (string.IsNullOrEmpty(currentWindow))
                return new TranscriptUpdate(document, string.Empty, false);

            if (ignoredWindowActive)
            {
                currentWindow = ExtractAfterIgnoredWindow(currentWindow);
                if (string.IsNullOrEmpty(currentWindow))
                    return new TranscriptUpdate(document, string.Empty, false);
            }

            bool safetyViolation = false;

            if (string.IsNullOrEmpty(previousWindow))
            {
                if (appendNextWindow && !string.IsNullOrEmpty(document))
                {
                    int separatorLength = SeparatorLength(document, currentWindow);
                    windowStart = document.Length + separatorLength;
                    document = Join(document, currentWindow);
                }
                else
                {
                    document = currentWindow;
                    windowStart = 0;
                }

                previousWindow = currentWindow;
                appendNextWindow = false;
            }
            else
            {
                var anchor = FindLongestCharacterAnchor(previousWindow, currentWindow);
                bool sameLeadingWord = HaveSameLeadingWord(previousWindow, currentWindow);
                if (anchor.CharacterLength < MinimumAnchorCharacters)
                {
                    if (sameLeadingWord &&
                        previousWindow.Length < 100 &&
                        currentWindow.Length >= previousWindow.Length)
                    {
                        document = document[..windowStart] + currentWindow;
                    }
                    else if (windowStart == 0 &&
                             previousWindow.Length < 100 &&
                             currentWindow.Length >= previousWindow.Length)
                    {
                        document = currentWindow;
                        windowStart = 0;
                    }
                    else
                    {
                        int previousDocumentLength = document.Length;
                        int separatorLength = SeparatorLength(document, currentWindow);
                        document = Join(document, currentWindow);
                        windowStart = previousDocumentLength + separatorLength;
                    }
                }
                else
                {
                    bool sameWindowStart = sameLeadingWord &&
                        Math.Abs(
                            anchor.PreviousCharacterIndex -
                            anchor.CurrentCharacterIndex) <= MaximumLeadingAnchorDrift;
                    int newWindowStart = sameWindowStart
                        ? windowStart
                        : Math.Clamp(
                            windowStart + anchor.PreviousCharacterIndex - anchor.CurrentCharacterIndex,
                            0,
                            document.Length);
                    int prefixLength = Math.Min(newWindowStart, document.Length);
                    string candidate = document[..prefixLength] + currentWindow;

                    if (committedLength > 0 &&
                        (candidate.Length < committedLength ||
                         !candidate.AsSpan(0, committedLength)
                             .SequenceEqual(document.AsSpan(0, committedLength))))
                    {
                        safetyViolation = true;
                        int currentOffset = Math.Clamp(
                            committedLength - newWindowStart,
                            0,
                            currentWindow.Length);
                        document = Join(
                            document[..committedLength],
                            currentWindow[currentOffset..]);
                    }
                    else
                    {
                        document = candidate;
                    }

                    windowStart = newWindowStart;
                }

                previousWindow = currentWindow;
            }

            int safeBoundary = windowStart;
            if (safeBoundary < committedLength)
            {
                safetyViolation = true;
                safeBoundary = committedLength;
            }

            string newlyCommitted = string.Empty;
            if (safeBoundary > committedLength)
            {
                newlyCommitted = document[committedLength..safeBoundary].Trim();
                committedLength = safeBoundary;
            }

            return new TranscriptUpdate(document, newlyCommitted, safetyViolation);
        }

        public string FlushPending()
        {
            string pending = PendingText;
            committedLength = document.Length;
            return pending;
        }

        public string StartNewSegment()
        {
            string pending = FlushPending();
            previousWindow = string.Empty;
            windowStart = document.Length;
            appendNextWindow = !string.IsNullOrEmpty(document);
            ClearIgnoredWindow();
            return pending;
        }

        public void PrimeIgnoredWindow(string snapshot)
        {
            ignoredPreviousWindow = Normalize(snapshot);
            ignoredBoundary = ignoredPreviousWindow.Length;
            ignoredWindowActive = ignoredPreviousWindow.Length > 0;
        }

        public void Reset()
        {
            document = string.Empty;
            previousWindow = string.Empty;
            windowStart = 0;
            committedLength = 0;
            appendNextWindow = false;
            ClearIgnoredWindow();
        }

        private string ExtractAfterIgnoredWindow(string currentWindow)
        {
            if (currentWindow.StartsWith(ignoredPreviousWindow, StringComparison.Ordinal))
            {
                int prefixBoundary = Math.Min(ignoredBoundary, currentWindow.Length);
                string prefixCapturedSuffix = currentWindow[prefixBoundary..].Trim();
                ignoredPreviousWindow = currentWindow;
                ignoredBoundary = prefixBoundary;
                return prefixCapturedSuffix;
            }

            if (ignoredPreviousWindow.StartsWith(currentWindow, StringComparison.Ordinal))
            {
                ignoredPreviousWindow = currentWindow;
                ignoredBoundary = Math.Min(ignoredBoundary, currentWindow.Length);
                return string.Empty;
            }

            CharacterAnchor anchor = FindLongestCharacterAnchor(
                ignoredPreviousWindow,
                currentWindow);

            if (anchor.CharacterLength < MinimumAnchorCharacters)
            {
                if (HaveSameLeadingWord(ignoredPreviousWindow, currentWindow))
                {
                    ignoredPreviousWindow = currentWindow;
                    ignoredBoundary = currentWindow.Length;
                    return string.Empty;
                }

                ClearIgnoredWindow();
                return currentWindow;
            }

            int currentBoundary = Math.Clamp(
                ignoredBoundary - anchor.PreviousCharacterIndex + anchor.CurrentCharacterIndex,
                0,
                currentWindow.Length);
            string capturedSuffix = currentWindow[currentBoundary..].Trim();

            ignoredPreviousWindow = currentWindow;
            ignoredBoundary = currentBoundary;
            if (currentBoundary == 0)
                ClearIgnoredWindow();

            return capturedSuffix;
        }

        private void ClearIgnoredWindow()
        {
            ignoredPreviousWindow = string.Empty;
            ignoredBoundary = 0;
            ignoredWindowActive = false;
        }

        private static string Normalize(string text)
        {
            return Whitespace().Replace(text, " ").Trim();
        }

        private static bool HaveSameLeadingWord(string previous, string current)
        {
            Match previousMatch = LeadingWord().Match(previous);
            Match currentMatch = LeadingWord().Match(current);
            return previousMatch.Success && currentMatch.Success &&
                   string.Equals(
                       previousMatch.Groups[1].Value,
                       currentMatch.Groups[1].Value,
                       StringComparison.OrdinalIgnoreCase);
        }

        private static string Join(string prefix, string suffix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
                return suffix.TrimStart();
            if (string.IsNullOrWhiteSpace(suffix))
                return prefix.TrimEnd();
            return prefix.TrimEnd() + " " + suffix.TrimStart();
        }

        private static int SeparatorLength(string prefix, string suffix)
        {
            return string.IsNullOrWhiteSpace(prefix) || string.IsNullOrWhiteSpace(suffix) ? 0 : 1;
        }

        private static CharacterAnchor FindLongestCharacterAnchor(string previous, string current)
        {
            if (previous.Length == 0 || current.Length == 0)
                return default;

            var states = BuildSuffixAutomaton(previous);
            int stateIndex = 0;
            int currentLength = 0;
            int bestLength = 0;
            int bestCurrentEnd = 0;
            int bestStateIndex = 0;

            for (int currentIndex = 0; currentIndex < current.Length; currentIndex++)
            {
                char value = current[currentIndex];
                while (stateIndex != 0 && !states[stateIndex].Transitions.ContainsKey(value))
                {
                    stateIndex = states[stateIndex].Link;
                    currentLength = Math.Min(currentLength, states[stateIndex].Length);
                }

                if (states[stateIndex].Transitions.TryGetValue(value, out int nextState))
                {
                    stateIndex = nextState;
                    currentLength++;
                }
                else
                {
                    stateIndex = 0;
                    currentLength = 0;
                }

                if (currentLength > bestLength)
                {
                    bestLength = currentLength;
                    bestCurrentEnd = currentIndex;
                    bestStateIndex = stateIndex;
                }
            }

            if (bestLength == 0)
                return default;

            bestStateIndex = FindStateForLength(states, bestStateIndex, bestLength);
            int previousEnd = states[bestStateIndex].FirstPosition;

            return new CharacterAnchor(
                previousEnd - bestLength + 1,
                bestCurrentEnd - bestLength + 1,
                bestLength);
        }

        private static List<SuffixState> BuildSuffixAutomaton(string text)
        {
            var states = new List<SuffixState>(text.Length * 2)
            {
                new() { Link = -1 }
            };
            int last = 0;

            for (int position = 0; position < text.Length; position++)
            {
                char value = text[position];
                int current = states.Count;
                states.Add(new SuffixState
                {
                    Length = states[last].Length + 1,
                    FirstPosition = position
                });

                int parent = last;
                while (parent >= 0 && !states[parent].Transitions.ContainsKey(value))
                {
                    states[parent].Transitions[value] = current;
                    parent = states[parent].Link;
                }

                if (parent < 0)
                {
                    states[current].Link = 0;
                }
                else
                {
                    int target = states[parent].Transitions[value];
                    if (states[parent].Length + 1 == states[target].Length)
                    {
                        states[current].Link = target;
                    }
                    else
                    {
                        int clone = states.Count;
                        states.Add(new SuffixState
                        {
                            Length = states[parent].Length + 1,
                            Link = states[target].Link,
                            FirstPosition = states[target].FirstPosition,
                            Transitions = new Dictionary<char, int>(states[target].Transitions)
                        });

                        while (parent >= 0 &&
                               states[parent].Transitions.TryGetValue(value, out int linked) &&
                               linked == target)
                        {
                            states[parent].Transitions[value] = clone;
                            parent = states[parent].Link;
                        }

                        states[target].Link = clone;
                        states[current].Link = clone;
                    }
                }

                last = current;
            }

            return states;
        }

        private static int FindStateForLength(
            IReadOnlyList<SuffixState> states,
            int stateIndex,
            int length)
        {
            while (states[stateIndex].Link >= 0 &&
                   states[states[stateIndex].Link].Length >= length)
                stateIndex = states[stateIndex].Link;
            return stateIndex;
        }

        [GeneratedRegex(@"\s+")]
        private static partial Regex Whitespace();

        [GeneratedRegex(@"^[^\p{L}\p{N}_]*([\p{L}\p{N}_]+)")]
        private static partial Regex LeadingWord();

        private readonly record struct CharacterAnchor(
            int PreviousCharacterIndex,
            int CurrentCharacterIndex,
            int CharacterLength);

        private sealed class SuffixState
        {
            public int Length { get; set; }
            public int Link { get; set; }
            public int FirstPosition { get; set; }
            public Dictionary<char, int> Transitions { get; set; } = new();
        }
    }

    public readonly record struct TranscriptUpdate(
        string FullText,
        string NewlyCommittedText,
        bool SafetyViolation);
}
