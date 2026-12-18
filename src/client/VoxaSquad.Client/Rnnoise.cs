using RNNoise.NET;

namespace VoxaSquad.Client;

/// <summary>
/// Noise suppression via official RNNoise library (prebuilt DLL via NuGet
/// YellowDogMan.RRNoise.NET). Operates on 48 kHz mono 16-bit buffers.
/// Processes frames of 480 samples (10 ms). Frames that are not full 480-sample
/// frames are passed through unchanged.
/// </summary>
public sealed class Rnnoise : IDisposable
{
    public const int FrameSize = 480;

    private IntPtr _state;
    private readonly float[] _inF = new float[FrameSize];
    private readonly float[] _outF = new float[FrameSize];

    public bool IsAvailable { get; }

    public Rnnoise()
    {
        try
        {
            _state = Native.rnnoise_create(IntPtr.Zero);
            IsAvailable = _state != IntPtr.Zero;
        }
        catch
        {
            _state = IntPtr.Zero;
            IsAvailable = false;
        }
    }

    /// <summary>Process a buffer in-place. Frames not divisible into 480-sample
    /// chunks pass through unchanged.</summary>
    public void Process(short[] input, int offset, int count, short[] output, int outOffset)
    {
        if (!IsAvailable || count == 0)
        {
            Array.Copy(input, offset, output, outOffset, count);
            return;
        }

        int processed = 0;
        while (processed < count)
        {
            int chunk = Math.Min(FrameSize, count - processed);
            if (chunk != FrameSize)
            {
                // tail frame (< 10 ms) — pass through
                Array.Copy(input, offset + processed, output, outOffset + processed, chunk);
                processed += chunk;
                continue;
            }

            for (int i = 0; i < FrameSize; i++)
                _inF[i] = input[offset + processed + i] / 32768f;

            unsafe
            {
                fixed (float* inPtr = _inF, outPtr = _outF)
                {
                    Native.rnnoise_process_frame(_state, outPtr, inPtr);
                }
            }

            for (int i = 0; i < FrameSize; i++)
            {
                var v = _outF[i] * 32768f;
                output[outOffset + processed + i] = (short)Math.Clamp(v, -32768, 32767);
            }
            processed += chunk;
        }
    }

    public void Dispose()
    {
        if (_state != IntPtr.Zero)
        {
            Native.rnnoise_destroy(_state);
            _state = IntPtr.Zero;
        }
    }
}
