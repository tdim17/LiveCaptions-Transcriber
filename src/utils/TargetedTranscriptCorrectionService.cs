namespace LiveCaptionsTranscriber.utils
{
    public sealed class TargetedTranscriptCorrectionService
    {
        private const int ContextLength = 64;
        private readonly List<TargetedTranscriptCorrection> corrections = new();

        public Guid AddCorrection(
            string anchorDocument,
            int selectionStart,
            int selectionLength,
            string replacement)
        {
            if (selectionLength <= 0 || selectionStart < 0 ||
                selectionStart + selectionLength > anchorDocument.Length)
                throw new ArgumentOutOfRangeException(nameof(selectionLength));

            string original = anchorDocument.Substring(selectionStart, selectionLength);
            if (string.IsNullOrWhiteSpace(original))
                throw new ArgumentException("Select text to correct.", nameof(selectionLength));

            int leftStart = Math.Max(0, selectionStart - ContextLength);
            int rightStart = selectionStart + selectionLength;
            var correction = new TargetedTranscriptCorrection(
                Guid.NewGuid(),
                original,
                replacement ?? string.Empty,
                anchorDocument.Substring(leftStart, selectionStart - leftStart),
                anchorDocument.Substring(
                    rightStart,
                    Math.Min(ContextLength, anchorDocument.Length - rightStart)),
                selectionStart);
            corrections.Add(correction);
            return correction.Id;
        }

        public bool CanApply(Guid correctionId, string document)
        {
            TargetedTranscriptCorrection? correction =
                corrections.FirstOrDefault(item => item.Id == correctionId);
            return correction != null && FindBestMatch(document, correction) >= 0;
        }

        public void Remove(Guid correctionId)
        {
            corrections.RemoveAll(item => item.Id == correctionId);
        }

        public string Apply(string text)
        {
            string result = text ?? string.Empty;
            foreach (TargetedTranscriptCorrection correction in corrections)
            {
                int index = FindBestMatch(result, correction);
                if (index < 0)
                    continue;

                result = result.Remove(index, correction.Original.Length)
                    .Insert(index, correction.Replacement);
            }
            return result;
        }

        public void Reset()
        {
            corrections.Clear();
        }

        private static int FindBestMatch(
            string document,
            TargetedTranscriptCorrection correction)
        {
            int bestIndex = -1;
            int bestContextScore = -1;
            int bestDistance = int.MaxValue;
            int searchStart = 0;

            while (searchStart <= document.Length - correction.Original.Length)
            {
                int candidate = document.IndexOf(
                    correction.Original,
                    searchStart,
                    StringComparison.Ordinal);
                if (candidate < 0)
                    break;

                int leftScore = CommonSuffixLength(
                    document,
                    candidate,
                    correction.LeftContext);
                int rightScore = CommonPrefixLength(
                    document,
                    candidate + correction.Original.Length,
                    correction.RightContext);
                int contextScore = leftScore + rightScore;
                int distance = Math.Abs(candidate - correction.PreferredIndex);
                if (contextScore > bestContextScore ||
                    contextScore == bestContextScore && distance < bestDistance)
                {
                    bestIndex = candidate;
                    bestContextScore = contextScore;
                    bestDistance = distance;
                }

                searchStart = candidate + Math.Max(1, correction.Original.Length);
            }

            return bestIndex;
        }

        private static int CommonSuffixLength(
            string document,
            int candidateStart,
            string context)
        {
            int matched = 0;
            while (matched < context.Length && candidateStart - matched - 1 >= 0 &&
                   document[candidateStart - matched - 1] ==
                       context[context.Length - matched - 1])
                matched++;
            return matched;
        }

        private static int CommonPrefixLength(
            string document,
            int candidateEnd,
            string context)
        {
            int matched = 0;
            while (matched < context.Length && candidateEnd + matched < document.Length &&
                   document[candidateEnd + matched] == context[matched])
                matched++;
            return matched;
        }
    }

    public sealed record TargetedTranscriptCorrection(
        Guid Id,
        string Original,
        string Replacement,
        string LeftContext,
        string RightContext,
        int PreferredIndex);
}
