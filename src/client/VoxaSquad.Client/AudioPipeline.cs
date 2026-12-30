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

    /// <summary>Нативная голосовая цепочка после RNNoise: HP ~100 Гц → lowshelf -3дБ@300 →
    /// highshelf +3дБ@3к → мягкий гейт с гистерезисом → даун-компрессор 3:1 + makeup.
    /// Per-sample biquads (нулевая блочная задержка), огибающие сглажены — без кликов.</summary>
    public bool VoiceChainEnabled { get; set; } = true;

    // RBJ-коэффициенты биквадов (48k mono), нормированы на a0
    private readonly float[] _b0 = new float[3];
    private readonly float[] _b1 = new float[3];
    private readonly float[] _b2 = new float[3];
    private readonly float[] _a1 = new float[3];
    private readonly float[] _a2 = new float[3];
    // x1,x2,y1,y2 на каждый биквад
    private readonly float[][] _biqState = { new float[4], new float[4], new float[4] };
    private float _gateEnv = 0f, _gateGain = 0f, _compEnv = 0f, _compGain = 1f;
    // Параметры цепочки — настраиваются пресетом под тип микрофона (см. ApplyPreset)
    private float _hpHz = 100f;
    private float _lsDb = -3f, _hsDb = 3f;
    private float _gateOpenLin = 0.00562f;   // -45 dBFS
    private float _gateCloseLin = 0.00251f;  // -52 dBFS (гистерезис)
    private float _compThrLin = 0.0631f;     // -24 dBFS
    private float _compRatio = 3.0f;
    private float _makeupLin = 1.585f;       // +4 dB
    // Де-ессер: полосовой детектор 5–8 кГц, дакат только верхних частот пропорционально превышению
    private bool _deessOn = false;
    private const float DeessThrLin = 0.0316f;  // -30 dBFS
    private const float DeessMaxDuck = 0.7f;
    private readonly float[] _bpState = new float[4];
    private readonly float[] _hp4State = new float[4];
    private float _bp0, _bp1, _bp2, _bpa1, _bpa2;
    private float _hp40, _hp41, _hp42, _hp4a1, _hp4a2;
    private float _deessEnv = 0f;

    /// <summary>Пресеты под тип микрофона: динамический (низкий выход, проксимити-бас,
    /// меньше комнатного шума) vs конденсаторный (высокая чувствительность, ловит комнату/хисс).
    /// neutral = текущие откалиброванные значения.</summary>
    public void ApplyPreset(string preset)
    {
        switch (preset)
        {
            case "dynamic":
                _hpHz = 140f; _lsDb = -2f; _hsDb = 4f;
                _gateOpenLin = 0.00794f; _gateCloseLin = 0.00316f; // -42/-50 dBFS
                _compThrLin = 0.0398f; _compRatio = 3.5f; _makeupLin = 1.413f; // -28 dB, +3 dB
                _deessOn = true; // динамик блисткий на «с» — приглушаем 5–8 кГц
                break;
            case "radio":
                // агрессивная «радио-подача»: сильный комп + присутствие + де-ессер
                _hpHz = 120f; _lsDb = -3f; _hsDb = 5f;
                _gateOpenLin = 0.01f; _gateCloseLin = 0.00398f; // -40/-48 dBFS
                _compThrLin = 0.0316f; _compRatio = 6f; _makeupLin = 1.585f; // -30 dB, +4 dB
                _deessOn = true;
                break;
            case "condenser":
                _hpHz = 80f; _lsDb = -4f; _hsDb = 2f;
                _gateOpenLin = 0.01259f; _gateCloseLin = 0.00501f; // -38/-46 dBFS (жёстче гейт против хисса)
                _compThrLin = 0.1f; _compRatio = 4f; _makeupLin = 1.0f; // -20 dB, без makeup
                break;
            default: // neutral
                _hpHz = 100f; _lsDb = -3f; _hsDb = 3f;
                _gateOpenLin = 0.00562f; _gateCloseLin = 0.00251f;
                _compThrLin = 0.0631f; _compRatio = 3f; _makeupLin = 1.259f; // -24 dB, +2 dB
                _deessOn = false;
                break;
        }
        InitChainCoeffs();
    }
    private readonly short[] _chainShort = new short[FrameSamples];

    private void InitChainCoeffs()
    {
        BiquadHP(_hpHz, 0.707, 0);
        Shelf(300, _lsDb, 0.707, 1);
        Shelf(3000, _hsDb, 0.707, 2);
        // де-ессер: BP 6500 Гц Q=1.0 + HP 4 кГц для дакатинга верхних частот
        BiquadBP(6500, 1.0, _bpState);
        BiquadHP4(_hp4State);
    }

    private void BiquadBP(double f0, double q, float[] st)
    {
        double w = 2 * Math.PI * f0 / SampleRate;
        double cw = Math.Cos(w), sw = Math.Sin(w);
        double alpha = sw / (2 * q);
        double a0 = 1 + alpha;
        _bp0 = (float)(sw / 2 / a0);
        _bp1 = 0f;
        _bp2 = (float)(-sw / 2 / a0);
        _bpa1 = (float)(-2 * cw / a0);
        _bpa2 = (float)((1 - alpha) / a0);
    }

    private void BiquadHP4(float[] st)
    {
        double w = 2 * Math.PI * 4000 / SampleRate;
        double cw = Math.Cos(w), sw = Math.Sin(w);
        double alpha = sw / (2 * 0.707);
        double a0 = 1 + alpha;
        _hp40 = (float)((1 + cw) / 2 / a0);
        _hp41 = (float)(-(1 + cw) / a0);
        _hp42 = (float)((1 + cw) / 2 / a0);
        _hp4a1 = (float)(-2 * cw / a0);
        _hp4a2 = (float)((1 - alpha) / a0);
    }

    private void BiquadHP(double f0, double q, int idx)
    {
        double w = 2 * Math.PI * f0 / SampleRate;
        double cw = Math.Cos(w), sw = Math.Sin(w);
        double alpha = sw / (2 * q);
        double a0 = 1 + alpha;
        _b0[idx] = (float)((1 + cw) / 2 / a0);
        _b1[idx] = (float)(-(1 + cw) / a0);
        _b2[idx] = (float)((1 + cw) / 2 / a0);
        _a1[idx] = (float)(-2 * cw / a0);
        _a2[idx] = (float)((1 - alpha) / a0);
    }

    private void Shelf(double f0, double gainDb, double q, int idx)
    {
        double w = 2 * Math.PI * f0 / SampleRate;
        double cw = Math.Cos(w), sw = Math.Sin(w);
        double A = Math.Pow(10, gainDb / 20);
        double alpha = sw / (2 * q);
        double sq = 2 * Math.Sqrt(A) * alpha;
        bool high = gainDb > 0;
        double b0, b1, b2, a0, a1, a2;
        if (high)
        {
            b0 = A * ((A + 1) + (A - 1) * cw + sq);
            b1 = -2 * ((A - 1) + (A + 1) * cw);
            b2 = A * ((A + 1) + (A - 1) * cw - sq);
            a0 = (A + 1) - (A - 1) * cw + sq;
            a1 = 2 * ((A - 1) - (A + 1) * cw);
            a2 = (A + 1) - (A - 1) * cw - sq;
        }
        else
        {
            b0 = A * ((A + 1) - (A - 1) * cw + sq);
            b1 = 2 * A * ((A - 1) - (A + 1) * cw);
            b2 = A * ((A + 1) - (A - 1) * cw - sq);
            a0 = (A + 1) + (A - 1) * cw + sq;
            a1 = -2 * ((A - 1) + (A + 1) * cw);
            a2 = (A + 1) + (A - 1) * cw - sq;
        }
        _b0[idx] = (float)(b0 / a0);
        _b1[idx] = (float)(b1 / a0);
        _b2[idx] = (float)(b2 / a0);
        _a1[idx] = (float)(a1 / a0);
        _a2[idx] = (float)(a2 / a0);
    }

    /// <summary>Пересылает короткий сегмент через цепочку в _chainShort[0..n).</summary>
    private void ProcessChain(short[] src, int off, int n)
    {
        if (!VoiceChainEnabled)
        {
            Array.Copy(src, off, _chainShort, 0, n);
            return;
        }
        // огибающие по сэмпл-коэффициентам 48k: release ~300мс, гейт/компр ~30мс
        const float rel = 0.99993f, gsm = 0.9993f, csm = 0.9995f;
        for (int i = 0; i < n; i++)
        {
            float x = src[off + i] / 32768f;
            // три биквада подряд (DF-II transposed)
            for (int s = 0; s < 3; s++)
            {
                var st = _biqState[s];
                float y = _b0[s] * x + st[2];
                st[3] = _b1[s] * x + st[1] - _a1[s] * y;
                st[1] = _b2[s] * x - _a2[s] * y;
                st[0] = x; st[2] = y;
                x = y;
            }
            // гейт: огибающая |x|, гистерезис open/close, плавный переход к целевому gain
            float ax = Math.Abs(x);
            _gateEnv = ax > _gateEnv ? ax : _gateEnv * rel + ax * (1 - rel);
            float target = _gateEnv > _gateOpenLin ? 1f : (_gateEnv < _gateCloseLin ? 0f : _gateGain);
            _gateGain += (target - _gateGain) * (1 - gsm);
            x *= _gateGain;
            // компрессор: детектор-огибающая, мягкий порог выше CompThr, makeup
            float cx = Math.Abs(x);
            _compEnv = cx > _compEnv ? cx : _compEnv * rel + cx * (1 - rel);
            // makeup применяется постоянно (не только выше порога) — нет скачка уровня на пересечении порога
            double grDb = 0;
            if (_compEnv > _compThrLin)
            {
                double dbOver = 20 * Math.Log10(_compEnv / _compThrLin);
                grDb = dbOver * (1 - 1 / _compRatio);
            }
            float gLin = (float)(Math.Pow(10, -grDb / 20) * _makeupLin);
            _compGain += (gLin - _compGain) * (1 - csm);
            float outF = x * _compGain;
            // де-ессер: детектор по BP 5–8к, дакат только HP4-составляющей пропорционально превышению порога
            if (_deessOn)
            {
                float b = _bp0 * outF + _bpState[2];
                _bpState[3] = _bp1 * outF + _bpState[1] - _bpa1 * b;
                _bpState[1] = _bp2 * outF - _bpa2 * b;
                _bpState[0] = outF; _bpState[2] = b;
                float ab = Math.Abs(b);
                // мгновенный attack, release ~150мс
                const float dr = 0.99933f;
                _deessEnv = ab > _deessEnv ? ab : _deessEnv * dr + ab * (1 - dr);
                if (_deessEnv > DeessThrLin)
                {
                    float duck = Math.Min(DeessMaxDuck, 1f - DeessThrLin / _deessEnv);
                    float h4 = _hp40 * outF + _hp4State[2];
                    _hp4State[3] = _hp41 * outF + _hp4State[1] - _hp4a1 * h4;
                    _hp4State[1] = _hp42 * outF - _hp4a2 * h4;
                    _hp4State[0] = outF; _hp4State[2] = h4;
                    outF -= h4 * duck;
                }
            }
            float outS = outF;
            int clamped = outS > 1f ? short.MaxValue : (outS < -1f ? short.MinValue : (int)(outS * 32767f));
            _chainShort[i] = (short)clamped;
        }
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
        InitChainCoeffs();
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
                        ProcessChain(_nrOut, 0, RnnoiseFrame);
                        AppendSamples(_chainShort, 0, RnnoiseFrame);
                    }
                }
            }
            else
            {
                ProcessChain(samples, 0, count);
                AppendSamples(_chainShort, 0, count);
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
        // логарифмическая шкала VU: -55 dBFS → 0, 0 dBFS → 1; тишина прибивается к нулю.
        // Линейный rms*8 раньше прибивал шкалу к 100% на любом пресете из-за makeup/EQ.
        double db = 20 * Math.Log10(Math.Max(rms, 1e-6));
        float level = db < -55f ? 0f : (float)Math.Min(1.0, (db + 55) / 55);
        OnLevel?.Invoke(level);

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
