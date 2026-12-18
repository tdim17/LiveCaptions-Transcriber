using System.IO;
using System.Runtime.InteropServices;

namespace LiveCaptionsTranscriber.utils;

internal sealed class AudioSegmentMixer(long startFrame)
{
    private const int Channels = 2;
    private const int BlockFrames = 4096;
    private readonly List<AudioPacket> system = new();
    private readonly List<AudioPacket> microphone = new();
    private readonly int[] mix = new int[BlockFrames * Channels];
    private readonly short[] output = new short[BlockFrames * Channels];
    private long writtenThrough = startFrame;

    private sealed record AudioPacket(long Start, short[] Samples)
    {
        public long End => Start + Samples.Length / Channels;
    }

    public void Add(long frame, short[] samples, bool isMicrophone)
    {
        List<AudioPacket> packets = isMicrophone ? microphone : system;
        int frames = samples.Length / Channels;
        long nextFrame = Math.Max(writtenThrough, packets.Count == 0 ? writtenThrough : packets[^1].End);
        int skip = (int)Math.Clamp(nextFrame - frame, 0, frames);
        if (skip < frames)
            packets.Add(new AudioPacket(frame + skip, skip == 0 ? samples : samples[(skip * Channels)..]));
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
