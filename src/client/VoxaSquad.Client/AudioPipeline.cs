using OpusSharp.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace VoxaSquad.Client;

/// <summary>
/// Mic capture -> RNNoise -> opus encode -> WS binary frames;
/// inbound: WS binary frames -> opus decode -> speaker playback.
/// 48 kHz mono 16-bit throughout.
/// </summary>
public sealed class AudioPipeline : IDisposable
{
    private const int SampleRate = 48000;
    private const int FrameSamples = 960;   // 20 ms opus frame
    private const int RnnoiseFrame = 480;   // 10 ms rnnoise frame

    private readonly WsClient _ws;
    private readonly Rnnoise _rnnoise = new();

    /// <summary>Шумодав вкл/выкл; percent = wet/dry mix (100 = полностью очищенный сигнал).</summary>
    public bool NoiseSuppressionEnabled { get; set; } = true;
    public int NoiseSuppressionPercent { get; set; } = 100;
    private const int MaxBytesInFrame = 4000;

    private WasapiCapture? _capture;
    private WasapiOut? _output;
    private BufferedWaveProvider? _outBuffer;
    private readonly OpusEncoder _encoder = new(SampleRate, 1, OpusPredefinedValues.OPUS_APPLICATION_VOIP);
    private readonly OpusDecoder _decoder = new(SampleRate, 1);

    private readonly short[] _accum = new short[FrameSamples];
    private int _accumulatedSamples = 0;

    public bool IsCapturing => _capture?.CaptureState == CaptureState.Capturing;
    public bool IsPlaying => _output != null;

    /// <summary>Микрофон выключен: захват идёт, но opus-фреймы не отправляются.</summary>
    public bool MicMuted { get; set; }

    /// <summary>Динамик выключен: входящие opus-фреймы не воспроизводятся.</summary>
    public bool SpeakerMuted { get; set; }

    /// <summary>Уровень передаваемого аудио (RMS 0..1, после шумодава) — для VU-индикатора.</summary>
    public event Action<float>? OnLevel;

    public AudioPipeline(WsClient ws)
    {
        _ws = ws;
    }

    public void Start()
    {
        if (_capture != null) return;

        try
        {
            _capture = new WasapiCapture();
            _capture.DataAvailable += OnCaptureData;
            _capture.StartRecording();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Microphone unavailable: {ex.Message}", ex);
        }

        var outFormat = new WaveFormat(SampleRate, 16, 1);
        _outBuffer = new BufferedWaveProvider(outFormat)
        {
            DiscardOnBufferOverflow = true,
            ReadFully = false,
        };
        _output = new WasapiOut(AudioClientShareMode.Shared, 2);
        _output.Init(_outBuffer);
        _output.Play();
    }

    public void Stop()
    {
        if (_capture != null)
        {
            try { _capture.StopRecording(); } catch { }
            _capture.DataAvailable -= OnCaptureData;
            _capture.Dispose();
            _capture = null;
        }
        if (_output != null)
        {
            try { _output.Stop(); } catch { }
            _output.Dispose();
            _output = null;
        }
        _outBuffer = null;
        _accumulatedSamples = 0;
    }

    private void OnCaptureData(object? sender, WaveInEventArgs args)
    {
        int sampleCount = args.BytesRecorded / 2;
        if (sampleCount == 0) return;
        var samples = new short[sampleCount];
        Buffer.BlockCopy(args.Buffer, 0, samples, 0, args.BytesRecorded);

        int offset = 0;
        while (offset < sampleCount)
        {
            int chunk = Math.Min(RnnoiseFrame, sampleCount - offset);
            var chunkArr = new short[chunk];
            Array.Copy(samples, offset, chunkArr, 0, chunk);

            if (chunk == RnnoiseFrame && NoiseSuppressionEnabled)
            {
                var outArr = new short[RnnoiseFrame];
                _rnnoise.Process(chunkArr, 0, RnnoiseFrame, outArr, 0);
                int pct = Math.Clamp(NoiseSuppressionPercent, 0, 100);
                if (pct < 100)
                {
                    // wet/dry mix: смешиваем очищенный сигнал с исходным
                    float w = pct / 100f;
                    for (int i = 0; i < RnnoiseFrame; i++)
                        outArr[i] = (short)Math.Clamp(
                            chunkArr[i] * (1f - w) + outArr[i] * w, -32768, 32767);
                }
                chunkArr = outArr;
            }

            // RMS по тому, что реально уходит в кодировщик (после шумодава)
            double sumSq = 0;
            for (int i = 0; i < chunk; i++) sumSq += (double)chunkArr[i] * chunkArr[i];
            float rms = (float)Math.Sqrt(sumSq / chunk) / short.MaxValue;
            OnLevel?.Invoke(Math.Min(1f, rms * 8f));

            int room = Math.Min(FrameSamples - _accumulatedSamples, chunk);
            Array.Copy(chunkArr, 0, _accum, _accumulatedSamples, room);
            _accumulatedSamples += room;
            offset += chunk;

            if (_accumulatedSamples >= FrameSamples)
            {
                SendOpusFrame();
            }
        }
    }

    private async void SendOpusFrame()
    {
        if (MicMuted)
        {
            _accumulatedSamples = 0; // mute: фрейм отбрасывается, не кодируется
            return;
        }
        if (_accumulatedSamples < FrameSamples) return;
        try
        {
            var output = new byte[MaxBytesInFrame];
            int len = _encoder.Encode(_accum.AsSpan(), FrameSamples, output.AsSpan(), output.Length);
            if (len > 0)
            {
                var frame = new byte[len];
                Array.Copy(output, 0, frame, 0, len);
                await _ws.SendBinaryAsync(frame);
            }
        }
        catch { }
        _accumulatedSamples = 0;
    }

    public void OnInboundFrame(byte[] opus)
    {
        if (SpeakerMuted)
        {
            try { _outBuffer?.ClearBuffer(); } catch { } // мгновенная тишина, буфер чист
            return;
        }
        if (_output == null || _outBuffer == null) return;
        try
        {
            var outSamples = new short[FrameSamples];
            int len = _decoder.Decode(opus.AsSpan(), opus.Length, outSamples.AsSpan(), FrameSamples, false);
            if (len > 0)
            {
                var bytes = new byte[len * 2];
                Buffer.BlockCopy(outSamples, 0, bytes, 0, len * 2);
                _outBuffer.AddSamples(bytes, 0, len * 2);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        Stop();
        _encoder.Dispose();
        _decoder.Dispose();
        _rnnoise.Dispose();
    }
}
