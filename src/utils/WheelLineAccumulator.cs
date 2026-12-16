namespace LiveCaptionsTranscriber.utils
{
    internal sealed class WheelLineAccumulator
    {
        private const int DeltaPerLine = 120;
        private int remainder;

        public int Add(int delta)
        {
            int total = remainder + delta;
            remainder = total % DeltaPerLine;
            return total / DeltaPerLine;
        }

        public void Reset()
        {
            remainder = 0;
        }
    }
}
