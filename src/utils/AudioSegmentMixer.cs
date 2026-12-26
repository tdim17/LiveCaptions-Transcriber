using System.IO;
using System.Runtime.InteropServices;

namespace LiveCaptionsTranscriber.utils;

internal sealed class AudioSegmentMixer(long startFrame)
{
    private const int Channels = 2;
    private const int BlockFrames = 4096;
    // The observed WASAPI discontinuities were at most ten frames (0.23 ms at 44.1 kHz).
    private const int MaxInterpolatedGapFrames = 10;
    private readonly List<AudioPacket> system = new();
    private readonly List<AudioPacket> microphone = new();
    private readonly int[] mix = new int[BlockFrames * Channels];
    private readonly short[] output = new short[BlockFrames * Channels];
    private long writtenThrough = startFrame;
    private AudioPacket? lastSystemPacket;

    private sealed record AudioPacket(long Start, short[] Samples)
    {
        public long End => Start + Samples.Length / Channels;
    }

    public void Add(long frame, short[] samples, bool isMicrophone, long reportedSystemGapFrames = 0)
    {
        List<AudioPacket> packets = isMicrophone ? microphone : system;
        int frames = samples.Length / Channels;
        long nextFrame = Math.Max(writtenThrough, packets.Count == 0 ? writtenThrough : packets[^1].End);
        int skip = (int)Math.Clamp(nextFrame - frame, 0, frames);
        if (skip >= frames)
            return;

        var packet = new AudioPacket(frame + skip, skip == 0 ? samples : samples[(skip * Channels)..]);
        if (!isMicrophone)
        {
            if (reportedSystemGapFrames is > 0 and <= MaxInterpolatedGapFrames &&
                lastSystemPacket is { } previous && previous.End >= writtenThrough &&
                packet.Start - previous.End == reportedSystemGapFrames)
            {
                packets.Add(new AudioPacket(previous.End,
                    Interpolate(previous.Samples, packet.Samples, (int)reportedSystemGapFrames)));
            }
            lastSystemPacket = packet;
        }
        packets.Add(packet);
    }

    private static short[] Interpolate(short[] before, short[] after, int gapFrames)
    {
        var samples = new short[gapFrames * Channels];
        for (int frame = 0; frame < gapFrames; frame++)
        {
            double fraction = (frame + 1) / (double)(gapFrames + 1);
            for (int channel = 0; channel < Channels; channel++)
            {
                short left = before[before.Length - Channels + channel];
                samples[frame * Channels + channel] =
                    (short)Math.Round(left + (after[channel] - left) * fraction);
            }
        }
        return samples;
    }

    public void WriteThrough(Stream destination, long endFrame)
    {
        while (writtenThrough < endFrame)
        {
            int frames = (int)Math.Min(BlockFrames, endFrame - writtenThrough);
            int sampleCount = frames * Channels;
            Array.Clear(mix, 0, sampleCount);
            Accumulate(system, frames);
            Accumulate(microphone, frames);
            for (int i = 0; i < sampleCount; i++)
                output[i] = (short)Math.Clamp(mix[i], short.MinValue, short.MaxValue);

            destination.Write(MemoryMarshal.AsBytes(output.AsSpan(0, sampleCount)));
            writtenThrough += frames;
        }
    }

    private void Accumulate(List<AudioPacket> packets, int frames)
    {
        long blockEnd = writtenThrough + frames;
        foreach (AudioPacket packet in packets)
        {
            if (packet.Start >= blockEnd)
                break;
            long first = Math.Max(writtenThrough, packet.Start);
            long last = Math.Min(blockEnd, packet.End);
            int source = (int)(first - packet.Start) * Channels;
            int target = (int)(first - writtenThrough) * Channels;
            for (long i = first; i < last; i++)
            {
                mix[target++] += packet.Samples[source++];
                mix[target++] += packet.Samples[source++];
            }
        }
        packets.RemoveAll(packet => packet.End <= blockEnd);
    }
}
