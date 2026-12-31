using System.Runtime.InteropServices;

namespace Kvm.Audio;

/// <summary>Minimal ALSA PCM capture (S16_LE interleaved), port of alsa_pcm.cr.</summary>
public sealed unsafe partial class AlsaPcmCapture : IDisposable
{
    private const int SndPcmStreamCapture = 1;
    private const int SndPcmAccessRwInterleaved = 3;
    private const int SndPcmFormatS16Le = 2;

    private nint _handle;

    [LibraryImport("asound", EntryPoint = "snd_pcm_open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SndPcmOpen(nint* handle, string name, int stream, int mode);

    [LibraryImport("asound", EntryPoint = "snd_pcm_close")]
    private static partial int SndPcmClose(nint handle);

    [LibraryImport("asound", EntryPoint = "snd_pcm_hw_params_malloc")]
    private static partial int SndPcmHwParamsMalloc(nint* parameters);

    [LibraryImport("asound", EntryPoint = "snd_pcm_hw_params_any")]
    private static partial int SndPcmHwParamsAny(nint handle, nint parameters);

    [LibraryImport("asound", EntryPoint = "snd_pcm_hw_params_set_access")]
    private static partial int SndPcmHwParamsSetAccess(nint handle, nint parameters, int access);

    [LibraryImport("asound", EntryPoint = "snd_pcm_hw_params_set_format")]
    private static partial int SndPcmHwParamsSetFormat(nint handle, nint parameters, int format);

    [LibraryImport("asound", EntryPoint = "snd_pcm_hw_params_set_channels")]
    private static partial int SndPcmHwParamsSetChannels(nint handle, nint parameters, uint channels);

    [LibraryImport("asound", EntryPoint = "snd_pcm_hw_params_set_rate")]
    private static partial int SndPcmHwParamsSetRate(nint handle, nint parameters, uint rate, int dir);

    [LibraryImport("asound", EntryPoint = "snd_pcm_hw_params")]
    private static partial int SndPcmHwParams(nint handle, nint parameters);

    [LibraryImport("asound", EntryPoint = "snd_pcm_hw_params_free")]
    private static partial void SndPcmHwParamsFree(nint parameters);

    [LibraryImport("asound", EntryPoint = "snd_pcm_readi")]
    private static partial nint SndPcmReadi(nint handle, void* buffer, nuint frames);

    [LibraryImport("asound", EntryPoint = "snd_pcm_recover")]
    private static partial int SndPcmRecover(nint handle, int error, int silent);

    public AlsaPcmCapture(string device, int channels, int rate)
    {
        nint handle;
        if (SndPcmOpen(&handle, device, SndPcmStreamCapture, 0) != 0)
        {
            throw new IOException("ALSA open error");
        }

        _handle = handle;
        nint parameters;
        var rc = SndPcmHwParamsMalloc(&parameters);
        if (rc != 0 || parameters == 0)
        {
            Dispose();
            throw new IOException($"ALSA hw_params_malloc error: rc={rc}");
        }

        try
        {
            Check(SndPcmHwParamsAny(_handle, parameters), "hw_params_any");
            Check(SndPcmHwParamsSetAccess(_handle, parameters, SndPcmAccessRwInterleaved), "hw_params_set_access");
            Check(SndPcmHwParamsSetFormat(_handle, parameters, SndPcmFormatS16Le), "hw_params_set_format");
            Check(SndPcmHwParamsSetChannels(_handle, parameters, (uint)channels), "hw_params_set_channels");
            Check(SndPcmHwParamsSetRate(_handle, parameters, (uint)rate, 0), "hw_params_set_rate");
            Check(SndPcmHwParams(_handle, parameters), "hw_params");
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            SndPcmHwParamsFree(parameters);
        }
    }

    private static void Check(int rc, string operation)
    {
        if (rc != 0)
        {
            throw new IOException($"ALSA {operation} error: rc={rc}");
        }
    }

    /// <summary>Reads up to <paramref name="frames"/> frames; returns the frame count or a negative ALSA error.</summary>
    public int Read(Span<byte> buffer, int frames)
    {
        fixed (byte* ptr = buffer)
        {
            var read = (int)SndPcmReadi(_handle, ptr, (nuint)frames);
            // An overrun (the process was not scheduled in time) only loses some samples: restart and read again.
            return read < 0 && SndPcmRecover(_handle, read, 1) == 0 ? (int)SndPcmReadi(_handle, ptr, (nuint)frames) : read;
        }
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            SndPcmClose(_handle);
            _handle = 0;
        }
    }
}
