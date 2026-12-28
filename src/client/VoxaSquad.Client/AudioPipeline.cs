using System.Buffers.Binary;
using OpusSharp.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VoxaSquad.Client;

/// <summary>
/// Mic capture -> RNNoise -> opus encode -> WS binary frames;
/// inbound: WS binary frames -> opus decode -> speaker playback.
/// 48 kHz mono 16-bit throughout (device formats are converted/resampled).
/// </summary>
public sealed class AudioPipeline : IDisposable
{
    private const int SampleRate = 48000;
    private const int FrameSamples = 960;   // 20 ms opus frame
    private const int RnnoiseFrame = 480;   // 10 ms rnnoise frame

    private readonly WsClient _ws;
    private readonly Rnnoise _rnnoise = new();

    /// <summary>Фактические ID устройств после Start (для статусбара/комбо).</summary>
    public string? ActualMicDeviceId { get; private set; }
    public string? ActualSpkDeviceId { get; private set; }

    private static MMDevice? ResolveDevice(DataFlow flow, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var dev = enumerator.GetDevice(id);
            // устройство должно быть активно, иначе WASAPI бросит при старте
            return dev.State == DeviceState.Active ? dev : null;
        }
        catch { return null; }
    }

    private volatile bool _noiseSuppressionEnabled = true;
    /// <summary>Шумодав вкл/выкл (полный bypass RNNoise).</summary>
    public bool NoiseSuppressionEnabled
    {
        get => _noiseSuppressionEnabled;
        set => _noiseSuppressionEnabled = value;
    }
    private const int MaxBytesInFrame = 4000;

    private WasapiCapture? _capture;
    private BufferedWaveProvider? _captureBuffer;
    private IWaveProvider? _captureWave;
    private WasapiOut? _output;
    private volatile BufferedWaveProvider? _outBuffer;
    private IWaveProvider? _outputProvider;
    // Codec calls happen on capture and WS-receive threads; dispose happens on UI thread.
    private readonly object _codecLock = new();
    private volatile bool _disposed;
    private readonly OpusEncoder _encoder = new(SampleRate, 1, OpusPredefinedValues.OPUS_APPLICATION_VOIP);
    // One decoder per sender: a single shared decoder state corrupts simultaneous speech.
    private sealed class SenderState
    {
        public readonly OpusDecoder Decoder = new(SampleRate, 1);
        public int NextSeq = -1; // expected 16-bit sequence, -1 until first packet
    }
    private readonly Dictionary<int, SenderState> _decoders = new();
    private readonly Dictionary<int, long> _decoderLastSeen = new();
    private long _decoderPruneAt = 0;
    private const int MaxDecoders = 64;
    private const long DecoderIdleMs = 5000;
    private const int MaxPlcFrames = 10; // conceal up to 200 ms of loss, longer gaps resync
    private readonly byte[] _encodeOut = new byte[MaxBytesInFrame];
    private readonly short[] _decodeOut = new short[FrameSamples];
    private readonly byte[] _decodeBytes = new byte[FrameSamples * 2];

    private readonly short[] _accum = new short[FrameSamples];
    private int _accumulatedSamples = 0;
    private readonly short[] _nrIn = new short[RnnoiseFrame];
    private readonly short[] _nrOut = new short[RnnoiseFrame];
    private int _nrInCount = 0;
    private readonly byte[] _captureBytes = new byte[4096];
    private readonly short[] _capturePcm = new short[2048];
    private int _sending = 0;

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

    /// <summary>Перечисляет WASAPI-устройства для комбобоксов выбора.</summary>
    public static List<(string Id, string Name)> EnumerateCaptureDevices()
        => Enumerate(DataFlow.Capture);
    public static List<(string Id, string Name)> EnumerateRenderDevices()
        => Enumerate(DataFlow.Render);

    private static List<(string Id, string Name)> Enumerate(DataFlow flow)
    {
        var list = new List<(string, string)>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                string name;
                try { name = dev.FriendlyName; } catch { name = dev.ID; }
                list.Add((dev.ID, name));
            }
        }
        catch { }
        return list;
    }

    /// <summary>Активное устройство по умолчанию (для подписи «(по умолчанию)» в комбо).</summary>
    public static string? DefaultDeviceId(DataFlow flow)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia).ID;
        }
        catch { return null; }
    }

    /// <summary>Запуск с выбранными устройствами. deviceId == null/пусто → системное по умолчанию.
    /// Возвращает фактический ID (для статуса), бросает если устройство недоступно.</summary>
    public void Start(string? micDeviceId = null, string? spkDeviceId = null)
    {
        if (_capture != null) return;

        MMDevice? micDev = ResolveDevice(DataFlow.Capture, micDeviceId);
        MMDevice? spkDev = ResolveDevice(DataFlow.Render, spkDeviceId);
        ActualMicDeviceId = micDev?.ID ?? DefaultDeviceId(DataFlow.Capture);
        ActualSpkDeviceId = spkDev?.ID ?? DefaultDeviceId(DataFlow.Render);

        try
        {
            _capture = micDev != null ? new WasapiCapture(micDev) : new WasapiCapture();
            _captureBuffer = new BufferedWaveProvider(_capture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false,
            };
            // WASAPI shared capture usually gives float/stereo at device mix rate:
            // convert to mono float -> resample to 48k -> PCM16.
            ISampleProvider samples = _captureBuffer.ToSampleProvider();
            int channels = samples.WaveFormat.Channels;
            var matrix = new float[channels, 1];
            for (int i = 0; i < channels; i++) matrix[i, 0] = 1f / channels;
            samples = new ChannelMixerSampleProvider(samples, matrix);
            if (samples.WaveFormat.SampleRate != SampleRate)
                samples = new WdlResamplingSampleProvider(samples, SampleRate);
            _captureWave = samples.ToWaveProvider16();
            _capture.DataAvailable += OnCaptureData;
            _capture.StartRecording();
        }
        catch (Exception ex)
        {
            Stop();
            throw new InvalidOperationException($"Microphone unavailable: {ex.Message}", ex);
        }

        try
        {
            _outBuffer = new BufferedWaveProvider(new WaveFormat(SampleRate, 16, 1))
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false,
            };
            _output = spkDev != null
                ? new WasapiOut(spkDev, AudioClientShareMode.Shared, false, 2)
                : new WasapiOut(AudioClientShareMode.Shared, 2);
            IWaveProvider outputProvider = _outBuffer;
            int outRate = _output.OutputWaveFormat.SampleRate;
            if (outRate != SampleRate)
            {
                outputProvider = new WdlResamplingSampleProvider(
                    _outBuffer.ToSampleProvider(), outRate).ToWaveProvider16();
            }
            _outputProvider = outputProvider;
            _output.Init(outputProvider);
            _output.Play();
        }
        catch
        {
            Stop();
            throw;
        }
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
        _captureBuffer = null;
        _captureWave = null;
        _outBuffer = null;
        _outputProvider = null;
        _accumulatedSamples = 0;
        _nrInCount = 0;
    }

    private void OnCaptureData(object? sender, WaveInEventArgs args)
    {
        var buffer = _captureBuffer;
        var wave = _captureWave;
        if (buffer == null || wave == null || args.BytesRecorded <= 0) return;

        buffer.AddSamples(args.Buffer, 0, args.BytesRecorded);
        try
        {
            while (true)
            {
                int bytes = wave.Read(_captureBytes);
                if (bytes <= 0) break;
                int count = bytes / 2;
                Buffer.BlockCopy(_captureBytes, 0, _capturePcm, 0, count * 2);
                ProcessSamples(_capturePcm, count);
            }
        }
        catch { }
    }

    private void ProcessSamples(short[] samples, int count)
    {
        lock (_codecLock)
        {
            if (_disposed) return;
            if (_noiseSuppressionEnabled)
            {
                int offset = 0;
                while (offset < count)
                {
                    int take = Math.Min(RnnoiseFrame - _nrInCount, count - offset);
                    Array.Copy(samples, offset, _nrIn, _nrInCount, take);
                    _nrInCount += take;
                    offset += take;
                    if (_nrInCount == RnnoiseFrame)
                    {
                        _nrInCount = 0;
                        _rnnoise.Process(_nrIn, 0, RnnoiseFrame, _nrOut, 0);
                        AppendSamples(_nrOut, 0, RnnoiseFrame);
                    }
                }
            }
            else
            {
                AppendSamples(samples, 0, count);
            }
        }
    }

    private void AppendSamples(short[] samples, int offset, int count)
    {
        if (count <= 0) return;

        double sumSq = 0;
        for (int i = 0; i < count; i++)
        {
            double v = samples[offset + i];
            sumSq += v * v;
        }
        float rms = (float)Math.Sqrt(sumSq / count) / short.MaxValue;
        OnLevel?.Invoke(Math.Min(1f, rms * 8f));

        int pos = offset;
        int end = offset + count;
        while (pos < end)
        {
            int room = FrameSamples - _accumulatedSamples;
            int take = Math.Min(room, end - pos);
            Array.Copy(samples, pos, _accum, _accumulatedSamples, take);
            _accumulatedSamples += take;
            pos += take;
            if (_accumulatedSamples >= FrameSamples)
                SendOpusFrame();
        }
    }

    private void SendOpusFrame()
    {
        if (MicMuted)
        {
            _accumulatedSamples = 0; // mute: фрейм отбрасывается, не кодируется
            return;
        }
        byte[]? frame = null;
        lock (_codecLock)
        {
            if (!_disposed)
            {
                try
                {
                    int len = _encoder.Encode(_accum.AsSpan(), FrameSamples, _encodeOut.AsSpan(), _encodeOut.Length);
                    if (len > 0)
                    {
                        frame = new byte[len];
                        Array.Copy(_encodeOut, 0, frame, 0, len);
                    }
                }
                catch { }
            }
        }
        _accumulatedSamples = 0;
        if (frame != null) _ = SendFrameAsync(frame);
    }

    private async Task SendFrameAsync(byte[] frame)
    {
        // Drop a frame rather than queueing stale audio when the link is slow.
        if (Interlocked.Exchange(ref _sending, 1) == 1) return;
        try { await _ws.SendBinaryAsync(frame); }
        catch { }
        finally { Interlocked.Exchange(ref _sending, 0); }
    }

    /// <summary>Called from the WS receive thread: decode is kept off the UI thread.
    /// Frame layout: 4-byte big-endian sender id + 2-byte frame sequence + opus payload.</summary>
    public void OnInboundFrame(byte[] frame)
    {
        var outBuffer = _outBuffer;
        if (_disposed || outBuffer == null) return;
        if (SpeakerMuted)
        {
            try { outBuffer.ClearBuffer(); } catch { } // мгновенная тишина, буфер чист
            return;
        }
        if (frame.Length <= 6) return;
        int senderId = (int)BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan());
        int seq = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4));
        lock (_codecLock)
        {
            if (_disposed) return;
            long now = Environment.TickCount64;
            var state = GetState(senderId, now);
            _decoderLastSeen[senderId] = now;
            try
            {
                var decoder = state.Decoder;
                if (state.NextSeq < 0) state.NextSeq = seq;
                int diff = unchecked((short)(seq - (ushort)state.NextSeq)); // handles 16-bit wrap
                if (diff < 0)
                {
                    if (diff > -MaxPlcFrames) return; // slightly late/duplicate: drop
                    state.NextSeq = seq;             // far behind (long mute/reconnect): resync
                }
                else if (diff <= MaxPlcFrames)
                {
                    // Loss concealment for the missing frames (opus PLC on empty packet).
                    for (int i = 0; i < diff; i++)
                    {
                        int plcLen = decoder.Decode(Span<byte>.Empty, 0, _decodeOut.AsSpan(), FrameSamples, false);
                        if (plcLen > 0) AppendDecoded(outBuffer, plcLen);
                    }
                }
                int len = decoder.Decode(frame.AsSpan(6), frame.Length - 6, _decodeOut.AsSpan(), FrameSamples, false);
                if (len > 0) AppendDecoded(outBuffer, len);
                state.NextSeq = (seq + 1) & 0xFFFF;
            }
            catch { }
        }
    }

    private void AppendDecoded(BufferedWaveProvider outBuffer, int len)
    {
        Buffer.BlockCopy(_decodeOut, 0, _decodeBytes, 0, len * 2);
        outBuffer.AddSamples(_decodeBytes, 0, len * 2);
    }

    // Caller holds _codecLock.
    private SenderState GetState(int senderId, long now)
    {
        if (_decoders.TryGetValue(senderId, out var existing)) return existing;

        if (now >= _decoderPruneAt)
        {
            _decoderPruneAt = now + 1000;
            foreach (var id in _decoderLastSeen.Where(kv => now - kv.Value > DecoderIdleMs).Select(kv => kv.Key).ToList())
                DropState(id);
        }
        while (_decoders.Count >= MaxDecoders)
            DropState(_decoderLastSeen.MinBy(kv => kv.Value).Key);

        var state = new SenderState();
        _decoders[senderId] = state;
        return state;
    }

    private void DropState(int senderId)
    {
        _decoderLastSeen.Remove(senderId);
        if (_decoders.Remove(senderId, out var s))
        {
            try { s.Decoder.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        Stop();
        lock (_codecLock)
        {
            if (_disposed) return;
            _disposed = true;
            _encoder.Dispose();
            foreach (var s in _decoders.Values)
            {
                try { s.Decoder.Dispose(); } catch { }
            }
            _decoders.Clear();
            _decoderLastSeen.Clear();
            _rnnoise.Dispose();
        }
    }
}
