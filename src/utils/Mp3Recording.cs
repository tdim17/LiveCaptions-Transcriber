using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace LiveCaptionsTranscriber.utils;

internal sealed class Mp3Recording : IDisposable
{
    private const int SampleRate = 44100;
    private const int Channels = 2;
    private const int BufferedFrames = SampleRate / 5;
    private static readonly WaveFormat Format = new(SampleRate, 16, Channels);
    private readonly object sync = new();
    private readonly Func<bool> microphoneEnabled;
    private readonly Action<string> reportError;
    private readonly CancellationTokenSource polling = new();
    private readonly Task worker;
    private readonly FileStream pcm;
    private readonly string pcmPath;
    private readonly int bitrate;
    private CaptureInput? systemAudio;
    private CaptureInput? microphone;
    private AudioSegmentMixer? segment;
    private bool microphoneRequested;
    private string? captureError;
    private bool keepPcm;
    private long? segmentEnd;

    private sealed class CaptureInput(AudioClient client, int deviceRate)
    {
        public AudioClient Client { get; } = client;
        public AudioPacketTimeline Timeline { get; } = new(deviceRate, SampleRate);
        public long LastReadFrame { get; set; }

        public long LimitWrite(long limit, long now)
        {
            // Let a live device catch up if its clock runs slower than the wall clock.
            // A quiet loopback can stop sending packets altogether.
            return now - LastReadFrame < BufferedFrames && Timeline.EndFrame is long end
                ? Math.Min(limit, end)
                : limit;
        }
    }

    public Mp3Recording(int bitrateKbps, Func<bool> microphoneEnabled, Action<string> reportError)
    {
        bitrate = bitrateKbps * 1000;
        if (!MediaFoundationEncoder.GetEncodeBitrates(AudioSubtypes.MFAudioFormat_MP3, SampleRate, Channels)
                .Contains(bitrate))
            throw new InvalidOperationException($"Windows cannot encode MP3 at {bitrateKbps} kbps on this PC.");

        this.microphoneEnabled = microphoneEnabled;
        this.reportError = reportError;
        Directory.CreateDirectory(AppPaths.TranscriptsDirectory);
        pcmPath = Path.Combine(AppPaths.TranscriptsDirectory, $".recording-{Guid.NewGuid():N}.pcm");
        pcm = new FileStream(pcmPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        worker = Task.Run(PollAudio);
    }

    public void PrepareSegment(bool requireAudio)
    {
        lock (sync)
        {
            try
            {
                systemAudio = OpenInput(DataFlow.Render);
                microphoneRequested = microphoneEnabled();
                if (microphoneRequested)
                    OpenMicrophone(requireAudio);
            }
            catch (Exception error)
            {
                CloseInputs();
                if (requireAudio)
                    throw;
                RecordError($"System audio: {error.Message}");
            }
        }
    }

    public void BeginSegment()
    {
        lock (sync)
        {
            segmentEnd = null;
            segment = new AudioSegmentMixer(CurrentFrame());
        }
    }

    public void MarkSegmentEnd()
    {
        lock (sync)
            segmentEnd ??= CurrentFrame();
    }

    public void Pause()
    {
        lock (sync)
        {
            if (segment != null)
            {
                long end = segmentEnd ?? CurrentFrame();
                // Give WASAPI time to deliver frames that precede the button press.
                Thread.Sleep(60);
                DrainInputs(end);
                WriteSegmentThrough(end);
            }
            segment = null;
            segmentEnd = null;
            CloseInputs();
        }
    }

    public string Finish(string transcriptPath)
    {
        Pause();
        string destination = Path.ChangeExtension(transcriptPath, ".mp3");
        string staging = destination + "." + Guid.NewGuid().ToString("N") + ".mp3";
        try
        {
            if (pcm.Length == 0)
                throw new InvalidOperationException("The recording contains no audio frames.");
            pcm.Flush();
            pcm.Position = 0;
            using (var input = new RawSourceWaveStream(pcm, Format))
                MediaFoundationEncoder.EncodeToMp3(input, staging, bitrate);
            File.Move(staging, destination);
        }
        catch (Exception error)
        {
            keepPcm = File.Exists(pcmPath) && new FileInfo(pcmPath).Length > 0;
            if (File.Exists(staging))
                File.Delete(staging);
            string recovery = keepPcm ? $" Temporary PCM audio was kept at {pcmPath}." : string.Empty;
            throw new InvalidOperationException($"Could not save MP3. {error.Message}{recovery}", error);
        }

        if (captureError != null)
            reportError($"MP3 saved with a capture interruption. {captureError}");
        return destination;
    }

    private void PollAudio()
    {
        while (!polling.Token.WaitHandle.WaitOne(15))
        {
            lock (sync)
            {
                if (segment == null)
                    continue;

                long now = CurrentFrame();
                DrainInputs(long.MaxValue);
                if (segmentEnd == null)
                    UpdateMicrophone();
                long through = Math.Min(now - BufferedFrames, segmentEnd ?? long.MaxValue);
                through = systemAudio?.LimitWrite(through, now) ?? through;
                through = microphone?.LimitWrite(through, now) ?? through;
                WriteSegmentThrough(through);
            }
        }
    }

    private void UpdateMicrophone()
    {
        bool requested = microphoneEnabled();
        if (requested == microphoneRequested)
            return;

        microphoneRequested = requested;
        if (requested)
            OpenMicrophone(requireAudio: false);
        else
            CloseInput(ref microphone);
    }

    private void OpenMicrophone(bool requireAudio)
    {
        try { microphone = OpenInput(DataFlow.Capture); }
        catch (Exception error) when (!requireAudio)
        {
            RecordError($"Microphone: {error.Message}");
        }
    }

    private static CaptureInput OpenInput(DataFlow flow)
    {
        using var devices = new MMDeviceEnumerator();
        using MMDevice device = devices.GetDefaultAudioEndpoint(flow, Role.Console);
        AudioClient client = device.AudioClient;
        try
        {
            int deviceRate = client.MixFormat.SampleRate;
            var flags = AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
            if (flow == DataFlow.Render)
                flags |= AudioClientStreamFlags.Loopback;
            client.Initialize(AudioClientShareMode.Shared, flags, 2_000_000, 0, Format, Guid.Empty);
            _ = client.AudioCaptureClient;
            client.Start();
            return new CaptureInput(client, deviceRate);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private void DrainInputs(long endFrame)
    {
        Drain(ref systemAudio, isMicrophone: false, endFrame);
        Drain(ref microphone, isMicrophone: true, endFrame);
    }

    private void Drain(ref CaptureInput? input, bool isMicrophone, long endFrame)
    {
        if (input is not CaptureInput active)
            return;

        try
        {
            AudioCaptureClient capture = active.Client.AudioCaptureClient;
            while (capture.GetNextPacketSize() > 0)
            {
                IntPtr data = capture.GetBuffer(out int count, out AudioClientBufferFlags flags,
                    out long deviceFrame, out long position);
                if (count == 0)
                    break;
                try
                {
                    bool discontinuity = (flags & AudioClientBufferFlags.DataDiscontinuity) != 0;
                    if (discontinuity)
                        Debug.WriteLine("WASAPI reported a discontinuity in the audio stream.");
                    long observedFrame = CurrentFrame();
                    bool afterIdle = active.LastReadFrame != 0 &&
                        observedFrame - active.LastReadFrame >= BufferedFrames;
                    active.LastReadFrame = observedFrame;
                    long? clockFrame = position > 0 && (flags & AudioClientBufferFlags.TimestampError) == 0
                        ? (long)Math.Round(position * (SampleRate / (double)TimeSpan.TicksPerSecond))
                        : null;
                    long frame = active.Timeline.Place(deviceFrame, count, clockFrame,
                        observedFrame, discontinuity, afterIdle);
                    if ((flags & AudioClientBufferFlags.Silent) != 0)
                        continue;

                    // At a boundary, keep only frames from the selected interval.
                    int frames = (int)Math.Clamp(endFrame - frame, 0, count);
                    if (frames > 0)
                    {
                        var samples = new short[frames * Channels];
                        Marshal.Copy(data, samples, 0, samples.Length);
                        segment?.Add(frame, samples, isMicrophone,
                            isMicrophone ? 0 : active.Timeline.ReportedGapFrames);
                    }
                }
                finally
                {
                    capture.ReleaseBuffer(count);
                }
            }
        }
        catch (Exception error)
        {
            CloseInput(ref input);
            RecordError($"{(isMicrophone ? "Microphone" : "System audio")}: {error.Message}");
        }
    }

    private void WriteSegmentThrough(long endFrame)
    {
        try
        {
            segment?.WriteThrough(pcm, endFrame);
        }
        catch (IOException error)
        {
            segment = null;
            CloseInputs();
            RecordError($"Writing temporary audio: {error.Message}");
        }
    }

    private void RecordError(string message)
    {
        captureError ??= message;
        reportError(message);
    }

    private static long CurrentFrame() =>
        (long)Math.Round(Stopwatch.GetTimestamp() * (SampleRate / (double)Stopwatch.Frequency));

    private void CloseInputs()
    {
        CloseInput(ref microphone);
        CloseInput(ref systemAudio);
    }

    private static void CloseInput(ref CaptureInput? input)
    {
        AudioClient? client = input?.Client;
        input = null;
        if (client == null)
            return;
        try { client.Stop(); }
        catch (COMException) { }
        finally { client.Dispose(); }
    }

    public void Dispose()
    {
        polling.Cancel();
        worker.GetAwaiter().GetResult();
        CloseInputs();
        polling.Dispose();
        pcm.Dispose();
        if (!keepPcm)
            File.Delete(pcmPath);
    }
}
