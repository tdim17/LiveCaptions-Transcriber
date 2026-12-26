namespace LiveCaptionsTranscriber.utils;

internal sealed class AudioPacketTimeline(int deviceRate, int outputRate)
{
    private long anchorDeviceFrame;
    private long anchorOutputFrame;
    private long? previousDeviceFrame;
    private int previousFrameCount;
    private int? positionRate;

    public long? EndFrame { get; private set; }
    public long ReportedGapFrames { get; private set; }

    public long Place(long deviceFrame, int frameCount, long? clockFrame, long observedFrame,
        bool discontinuity, bool afterIdle = false)
    {
        ReportedGapFrames = 0;
        long start;
        if (previousDeviceFrame is not long previous || afterIdle || deviceFrame < previous ||
            (discontinuity && deviceFrame == previous))
        {
            long fallback = afterIdle ? observedFrame - frameCount : EndFrame ?? observedFrame - frameCount;
            start = Math.Max(clockFrame ?? fallback, EndFrame ?? long.MinValue);
            anchorDeviceFrame = deviceFrame;
            anchorOutputFrame = start;
        }
        else
        {
            // The frame counter may advance in native units even for converted PCM.
            if (positionRate == null && !discontinuity)
            {
                long step = deviceFrame - previous;
                long nativeFrames = (long)Math.Round(step * (outputRate / (double)deviceRate));
                if (Math.Abs(step - previousFrameCount) <= 1)
                    positionRate = outputRate;
                else if (Math.Abs(nativeFrames - previousFrameCount) <= 1)
                    positionRate = deviceRate;
            }

            int rate = positionRate ?? deviceRate;
            double ratio = outputRate / (double)rate;
            start = anchorOutputFrame + (long)Math.Round((deviceFrame - anchorDeviceFrame) * ratio);
            if (EndFrame is long end)
            {
                if (discontinuity)
                {
                    // Count the reported gap once, without also carrying forward
                    // the rounding adjustment from the preceding packets.
                    long step = (long)Math.Round((deviceFrame - previous) * ratio);
                    ReportedGapFrames = Math.Max(0, step - previousFrameCount);
                    start = end + step - previousFrameCount;
                    anchorDeviceFrame = deviceFrame;
                    anchorOutputFrame = start;
                }
                else if (rate != outputRate && Math.Abs(start - end) <= 1)
                {
                    start = end;
                }
            }
        }

        previousDeviceFrame = deviceFrame;
        previousFrameCount = frameCount;
        EndFrame = Math.Max(EndFrame ?? start, start + frameCount);
        return start;
    }
}
