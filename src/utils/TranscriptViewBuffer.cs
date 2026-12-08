namespace LiveCaptionsTranscriber.utils
{
    public sealed class TranscriptViewBuffer
    {
        private string latestText = string.Empty;

        public bool IsHeld { get; private set; }
        public string LatestText => latestText;

        public bool Receive(string? text)
        {
            string nextText = text ?? string.Empty;
            bool changed = !string.Equals(latestText, nextText, StringComparison.Ordinal);
            latestText = nextText;
            return changed && !IsHeld;
        }

        public void Hold()
        {
            IsHeld = true;
        }

        public string Release()
        {
            IsHeld = false;
            return latestText;
        }

        public void Reset(string? text)
        {
            latestText = text ?? string.Empty;
            IsHeld = false;
        }
    }
}
