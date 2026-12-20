using System.Runtime.InteropServices;
using WPods.Core;
using Timer = System.Threading.Timer;

namespace WPods.Audio;

/// <summary>What the Background sounds page shows.</summary>
public enum BackgroundStatus
{
    Off,
    /// <summary>On, but no pair is attached, so nothing plays.</summary>
    Waiting,
    Playing,
    /// <summary>On, but Windows refused to open the default output.</summary>
    Failed,
}

/// <summary>
/// Background sounds (ported from PodControl): plays a generated sound (<see cref="BackgroundNoise"/>) on the default
/// Windows output, which follows the AirPods, while the feature is on and a pair is attached. Starts and stops with a
/// fade. With Duck on, the sound dips to <see cref="DuckGain"/> while another app plays audio on the default output.
/// Playback runs on its own thread through winmm waveOut on WAVE_MAPPER, which stays on the device it was opened on, so
/// the stream is reopened whenever the default output endpoint changes (the AirPods' endpoint appears after the link
/// is up). Create before <see cref="ConnectionManager.Start"/>.
/// </summary>
public sealed unsafe partial class BackgroundSounds : IDisposable
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int BufferCount = 4;
    private const int BufferFrames = SampleRate / 25; // 40 ms
    private const double VolumeExponent = 1.5;
    private const double VolumeHeadroom = 2.0;
    /// <summary>Gain while another app plays audio and Duck is on (-12 dB).</summary>
    private const float DuckGain = 0.25f;
    private const float ActivityPeak = 0.01f;
    private const int DuckPollMs = 250;
    // Other audio must be quiet this long before the sound comes back up, so gaps between tracks do not pump.
    private const int DuckHoldMs = 1500;
    private const double FadeDownSeconds = 0.08;
    private const double FadeUpSeconds = 0.30;
    private const int CrossfadeFrames = 2048;

    private readonly SettingsStore _settings;
    private readonly Lock _lock = new();
    private readonly Timer _duckTimer;
    private readonly int _ownProcess = Environment.ProcessId;
    // Under _lock.
    private ulong _address;
    private Thread? _thread;
    private bool _stopping;
    private bool _failed;
    private bool _disposed;
    private BackgroundStatus _status;
    // Read by the playback thread.
    private volatile float _volumeGain;
    private volatile float _duckGain = 1f;
    private volatile bool _duckOn;
    private volatile int _sound;
    // Duck timer only (_polling keeps overlapping timer callbacks out).
    private int _polling;
    private long _lastActivity;
    private void* _enumerator;

    public BackgroundSounds(ConnectionManager connections)
    {
        _settings = connections.Settings;
        _duckTimer = new Timer(static s => ((BackgroundSounds)s!).PollDuck(), this, Timeout.Infinite, Timeout.Infinite);
        BackgroundConfig config = _settings.Background;
        _volumeGain = VolumeGain(config.Volume);
        _sound = (int)config.Sound;
        connections.Attached += OnAttached;
        connections.Detached += OnDetached;
    }

    /// <summary><see cref="Status"/> changed; raised on the thread that changed it, must not block.</summary>
    public event Action? Changed;

    public BackgroundStatus Status
    {
        get
        {
            lock (_lock)
            {
                return _status;
            }
        }
    }

    public void SetEnabled(bool on)
    {
        lock (_lock)
        {
            BackgroundConfig config = _settings.Background;
            if (_disposed || config.Enabled == on)
            {
                return;
            }
            Save(config with { Enabled = on });
            Log.Info("background", on ? "on" : "off");
            _failed = false;
            ApplyLocked();
        }
    }

    public void SetSound(BackgroundSound sound)
    {
        lock (_lock)
        {
            BackgroundConfig config = _settings.Background;
            if (_disposed || config.Sound == sound)
            {
                return;
            }
            _sound = (int)sound;
            Save(config with { Sound = sound });
            Log.Info("background", $"sound {SettingsStore.BackgroundSoundName(sound)}");
        }
    }

    /// <summary>Sets the volume (0..100) at once; saved only when <paramref name="save"/> (slider released).</summary>
    public void SetVolume(int percent, bool save)
    {
        percent = Math.Clamp(percent, 0, 100);
        _volumeGain = VolumeGain(percent);
        if (!save)
        {
            return;
        }
        lock (_lock)
        {
            BackgroundConfig config = _settings.Background;
            if (!_disposed && config.Volume != percent)
            {
                Save(config with { Volume = percent });
            }
        }
    }

    public void SetDuck(bool on)
    {
        lock (_lock)
        {
            BackgroundConfig config = _settings.Background;
            if (_disposed || config.Duck == on)
            {
                return;
            }
            Save(config with { Duck = on });
            ApplyDuckLocked();
        }
    }

    public void Dispose()
    {
        Thread? thread;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _address = 0;
            ApplyLocked();
            thread = _thread;
        }
        // Lets the fade finish and the device close before the process exits.
        thread?.Join(1000);
        using var done = new ManualResetEvent(false);
        _duckTimer.Dispose(done);
        done.WaitOne(1000);
        if (_enumerator is not null)
        {
            Release(_enumerator);
            _enumerator = null;
        }
    }

    private void OnAttached(AapSession session)
    {
        lock (_lock)
        {
            _address = session.Address;
            _failed = false;
            ApplyLocked();
        }
    }

    private void OnDetached(AapSession session)
    {
        lock (_lock)
        {
            if (_address == session.Address)
            {
                _address = 0;
                ApplyLocked();
            }
        }
    }

    private void Save(BackgroundConfig config)
    {
        try
        {
            _settings.SetBackground(config);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("background", $"settings not saved: {e.Message}");
        }
    }

    // Starts or fades out the playback thread to match the settings and the attached pair.
    private void ApplyLocked()
    {
        bool wanted = !_disposed && _address != 0 && _settings.Background.Enabled && !_failed;
        if (wanted)
        {
            _stopping = false;
            if (_thread is null)
            {
                _thread = new Thread(Play) { IsBackground = true, Name = "WPods background sounds" };
                _thread.Start();
                Log.Info("background", $"started for {Mac.Format(_address)}");
            }
        }
        else if (_thread is not null && !_stopping)
        {
            _stopping = true;
            Log.Info("background", "stopping");
        }
        ApplyDuckLocked();
        UpdateStatusLocked();
    }

    private void ApplyDuckLocked()
    {
        bool poll = _thread is not null && !_stopping && _settings.Background.Duck;
        // A poll already running may still write _duckGain; with _duckOn off the playback thread ignores it.
        _duckOn = poll;
        _duckTimer.Change(poll ? DuckPollMs : Timeout.Infinite, poll ? DuckPollMs : Timeout.Infinite);
    }

    private void UpdateStatusLocked()
    {
        BackgroundStatus status = !_settings.Background.Enabled ? BackgroundStatus.Off
            : _failed ? BackgroundStatus.Failed
            : _thread is not null && !_stopping ? BackgroundStatus.Playing
            : BackgroundStatus.Waiting;
        if (status != _status)
        {
            _status = status;
            Changed?.Invoke();
        }
    }

    private static float VolumeGain(int percent) =>
        (float)(Math.Pow(Math.Clamp(percent, 0, 100) / 100.0, VolumeExponent) * VolumeHeadroom);

    // ---- Playback thread ----

    private void Play()
    {
        using var ready = new AutoResetEvent(false);
        var mixer = new Generator(_sound);
        float[] scratch = new float[BufferFrames * Channels];
        void* enumerator = null;
        CoInitializeEx(null, CoinitMultithreaded);
        try
        {
            while (true)
            {
                nint wave = 0;
                WaveHeader* headers = null;
                short* data = null;
                try
                {
                    // The stream stays on the output it opened on, so it is reopened when the default changes:
                    // the AirPods' audio endpoint appears a moment after the link and then becomes the default.
                    string output = DefaultOutputId(ref enumerator) ?? "";
                    var format = new WaveFormat
                    {
                        FormatTag = 1, // PCM
                        Channels = Channels,
                        SamplesPerSec = SampleRate,
                        AvgBytesPerSec = SampleRate * Channels * sizeof(short),
                        BlockAlign = Channels * sizeof(short),
                        BitsPerSample = 16,
                    };
                    int result = waveOutOpen(&wave, WaveMapper, &format, ready.SafeWaitHandle.DangerousGetHandle(), 0, CallbackEvent);
                    if (result != 0)
                    {
                        Fail($"waveOutOpen error {result}");
                        return;
                    }

                    int samples = BufferFrames * Channels;
                    headers = (WaveHeader*)NativeMemory.AllocZeroed(BufferCount, (nuint)sizeof(WaveHeader));
                    data = (short*)NativeMemory.AllocZeroed((nuint)(BufferCount * samples), sizeof(short));
                    for (int i = 0; i < BufferCount; i++)
                    {
                        headers[i].Data = data + (i * samples);
                        headers[i].BufferLength = (uint)(samples * sizeof(short));
                        waveOutPrepareHeader(wave, &headers[i], (uint)sizeof(WaveHeader));
                        // Marked done so the first pass fills every buffer.
                        headers[i].Flags |= HeaderDone;
                    }

                    long nextOutputCheck = Environment.TickCount64 + OutputPollMs;
                    while (true)
                    {
                        bool stopping;
                        lock (_lock)
                        {
                            stopping = _stopping;
                        }
                        // Fade target: silence while stopping, else volume times duck.
                        float target = stopping ? 0f : _volumeGain * (_duckOn ? _duckGain : 1f);
                        for (int i = 0; i < BufferCount; i++)
                        {
                            if ((headers[i].Flags & HeaderDone) == 0)
                            {
                                continue;
                            }
                            mixer.Render(scratch, _sound, target);
                            short* pcm = headers[i].Data;
                            for (int n = 0; n < samples; n++)
                            {
                                // Loud crests at high volume bend softly instead of hard-clipping.
                                pcm[n] = SoftLimiter.ToPcm16(scratch[n]);
                            }
                            headers[i].Flags &= ~HeaderDone;
                            result = waveOutWrite(wave, &headers[i], (uint)sizeof(WaveHeader));
                            if (result != 0)
                            {
                                Fail($"waveOutWrite error {result}");
                                return;
                            }
                        }
                        if (stopping && mixer.Gain < 0.0005f)
                        {
                            lock (_lock)
                            {
                                // A start during the fade clears _stopping; then this thread keeps playing.
                                if (_stopping)
                                {
                                    _thread = null;
                                    _stopping = false;
                                    UpdateStatusLocked();
                                    Log.Info("background", "stopped");
                                    return;
                                }
                            }
                        }
                        ready.WaitOne(200);
                        long now = Environment.TickCount64;
                        if (!stopping && now >= nextOutputCheck)
                        {
                            nextOutputCheck = now + OutputPollMs;
                            string? current = DefaultOutputId(ref enumerator);
                            if (current is not null && current != output)
                            {
                                Log.Info("background", "default output changed, reopening");
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    if (wave != 0)
                    {
                        waveOutReset(wave);
                        for (int i = 0; headers is not null && i < BufferCount; i++)
                        {
                            waveOutUnprepareHeader(wave, &headers[i], (uint)sizeof(WaveHeader));
                        }
                        waveOutClose(wave);
                    }
                    NativeMemory.Free(headers);
                    NativeMemory.Free(data);
                }
                // Only a default-output change gets here; a stop asked meanwhile ends the thread instead.
                lock (_lock)
                {
                    if (_stopping)
                    {
                        _thread = null;
                        _stopping = false;
                        UpdateStatusLocked();
                        Log.Info("background", "stopped");
                        return;
                    }
                }
            }
        }
        catch (Exception e)
        {
            Log.Error("background", "playback failed", e);
            Fail(e.Message);
        }
        finally
        {
            if (enumerator is not null)
            {
                Release(enumerator);
            }
            CoUninitialize();
        }
    }

    // Device id of the default console render endpoint, or null when Windows has no default output right now.
    private string? DefaultOutputId(ref void* enumerator)
    {
        void* created = enumerator;
        if (created is null)
        {
            if (CoCreateInstance(MmDeviceEnumeratorClass, null, ClsctxInprocServer, MmDeviceEnumeratorInterface, &created) < 0)
            {
                return null;
            }
            enumerator = created;
        }
        void* device = null;
        try
        {
            // IMMDeviceEnumerator::GetDefaultAudioEndpoint(eRender, eConsole)
            if (((delegate* unmanaged<void*, int, int, void**, int>)Slot(created, 4))(created, 0, 0, &device) < 0 || device is null)
            {
                return null;
            }
            nint id;
            // IMMDevice::GetId (CoTaskMemAlloc'd LPWSTR)
            if (((delegate* unmanaged<void*, nint*, int>)Slot(device, 5))(device, &id) < 0 || id == 0)
            {
                return null;
            }
            string value = Marshal.PtrToStringUni(id) ?? "";
            Marshal.FreeCoTaskMem(id);
            return value;
        }
        finally
        {
            if (device is not null)
            {
                Release(device);
            }
        }
    }

    // Playback thread: gives up until the next attach or toggle, so a missing output does not retry in a loop.
    private void Fail(string reason)
    {
        Log.Warn("background", $"output not available: {reason}");
        lock (_lock)
        {
            _thread = null;
            _stopping = false;
            _failed = true;
            ApplyDuckLocked();
            UpdateStatusLocked();
        }
    }

    /// <summary>Playback-thread state: the live sound, a crossfade from the previous one, and the smoothed gain.</summary>
    private sealed class Generator
    {
        private static readonly float FadeDown = (float)(1 - Math.Exp(-1 / (SampleRate * FadeDownSeconds)));
        private static readonly float FadeUp = (float)(1 - Math.Exp(-1 / (SampleRate * FadeUpSeconds)));

        private BackgroundNoise _current;
        private BackgroundNoise? _previous;
        private float[] _old = [];
        private int _sound;
        private int _fade;

        public Generator(int sound)
        {
            _sound = sound;
            _current = BackgroundNoise.Create((BackgroundSound)sound, SampleRate);
        }

        public float Gain { get; private set; }

        public void Render(float[] buffer, int sound, float target)
        {
            if (sound != _sound)
            {
                _sound = sound;
                _previous = _current;
                _current = BackgroundNoise.Create((BackgroundSound)sound, SampleRate);
                _fade = CrossfadeFrames;
            }
            _current.Fill(buffer);
            if (_previous is not null)
            {
                if (_old.Length != buffer.Length)
                {
                    _old = new float[buffer.Length];
                }
                _previous.Fill(_old);
            }
            float gain = Gain;
            float step = target < gain ? FadeDown : FadeUp;
            for (int i = 0; i + 1 < buffer.Length; i += 2)
            {
                gain += (target - gain) * step;
                float left = buffer[i];
                float right = buffer[i + 1];
                if (_previous is not null)
                {
                    // Equal-gain crossfade over CrossfadeFrames frames.
                    float next = 1f - ((float)_fade / CrossfadeFrames);
                    left = (left * next) + (_old[i] * (1f - next));
                    right = (right * next) + (_old[i + 1] * (1f - next));
                    if (--_fade <= 0)
                    {
                        _previous = null;
                    }
                }
                buffer[i] = left * gain;
                buffer[i + 1] = right * gain;
            }
            Gain = gain;
        }
    }

    // ---- Duck (timer thread, MTA) ----

    private void PollDuck()
    {
        if (Interlocked.Exchange(ref _polling, 1) != 0)
        {
            return;
        }
        try
        {
            long now = Environment.TickCount64;
            if (OtherAudioActive())
            {
                _lastActivity = now;
            }
            _duckGain = now - _lastActivity < DuckHoldMs ? DuckGain : 1f;
        }
        catch (Exception e)
        {
            // A missing audio service must not take the app down; play undimmed instead.
            Log.Warn("background", $"duck check failed: {e.Message}");
            _duckGain = 1f;
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }

    // True while a session of another process on the default render endpoint is active and audible.
    private bool OtherAudioActive()
    {
        if (_enumerator is null)
        {
            void* enumerator;
            if (CoCreateInstance(MmDeviceEnumeratorClass, null, ClsctxInprocServer, MmDeviceEnumeratorInterface, &enumerator) < 0)
            {
                return false;
            }
            _enumerator = enumerator;
        }
        void* device = null;
        void* manager = null;
        void* sessions = null;
        try
        {
            // IMMDeviceEnumerator::GetDefaultAudioEndpoint(eRender, eMultimedia)
            if (((delegate* unmanaged<void*, int, int, void**, int>)Slot(_enumerator, 4))(_enumerator, 0, 1, &device) < 0)
            {
                return false;
            }
            Guid managerId = AudioSessionManager2Interface;
            // IMMDevice::Activate
            if (((delegate* unmanaged<void*, Guid*, int, void*, void**, int>)Slot(device, 3))(device, &managerId, ClsctxAll, null, &manager) < 0)
            {
                return false;
            }
            // IAudioSessionManager2::GetSessionEnumerator
            if (((delegate* unmanaged<void*, void**, int>)Slot(manager, 5))(manager, &sessions) < 0)
            {
                return false;
            }
            int count;
            // IAudioSessionEnumerator::GetCount
            if (((delegate* unmanaged<void*, int*, int>)Slot(sessions, 3))(sessions, &count) < 0)
            {
                return false;
            }
            for (int i = 0; i < count; i++)
            {
                void* control;
                // IAudioSessionEnumerator::GetSession
                if (((delegate* unmanaged<void*, int, void**, int>)Slot(sessions, 4))(sessions, i, &control) < 0)
                {
                    continue;
                }
                bool active = SessionAudible(control);
                Release(control);
                if (active)
                {
                    return true;
                }
            }
            return false;
        }
        finally
        {
            if (sessions is not null)
            {
                Release(sessions);
            }
            if (manager is not null)
            {
                Release(manager);
            }
            if (device is not null)
            {
                Release(device);
            }
        }
    }

    private bool SessionAudible(void* control)
    {
        int state;
        // IAudioSessionControl::GetState: AudioSessionStateActive = 1
        if (((delegate* unmanaged<void*, int*, int>)Slot(control, 3))(control, &state) < 0 || state != 1)
        {
            return false;
        }
        void* control2;
        Guid control2Id = AudioSessionControl2Interface;
        if (((delegate* unmanaged<void*, Guid*, void**, int>)Slot(control, 0))(control, &control2Id, &control2) < 0)
        {
            return false;
        }
        uint process;
        // IAudioSessionControl2::GetProcessId and IsSystemSoundsSession (S_OK = system sounds)
        bool other = ((delegate* unmanaged<void*, uint*, int>)Slot(control2, 14))(control2, &process) >= 0
            && process != (uint)_ownProcess
            && ((delegate* unmanaged<void*, int>)Slot(control2, 15))(control2) != 0;
        Release(control2);
        if (!other)
        {
            return false;
        }
        void* meter;
        Guid meterId = AudioMeterInformationInterface;
        if (((delegate* unmanaged<void*, Guid*, void**, int>)Slot(control, 0))(control, &meterId, &meter) < 0)
        {
            return false;
        }
        float peak;
        // IAudioMeterInformation::GetPeakValue
        bool audible = ((delegate* unmanaged<void*, float*, int>)Slot(meter, 3))(meter, &peak) >= 0 && peak > ActivityPeak;
        Release(meter);
        return audible;
    }

    private static void* Slot(void* instance, int slot) => (*(void***)instance)[slot];

    private static void Release(void* instance) => ((delegate* unmanaged<void*, uint>)Slot(instance, 2))(instance);

    // ---- Interop ----

    private const int ClsctxInprocServer = 0x1;
    private const int ClsctxAll = 0x17;
    private const uint CoinitMultithreaded = 0x0;
    // The default output is polled this often while playing, to reopen the stream when Windows switches device.
    private const int OutputPollMs = 500;
    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint CallbackEvent = 0x50000;
    private const uint HeaderDone = 0x1;

    private static readonly Guid MmDeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid MmDeviceEnumeratorInterface = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid AudioSessionManager2Interface = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid AudioSessionControl2Interface = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
    private static readonly Guid AudioMeterInformationInterface = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public short* Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public nuint User;
        public uint Flags;
        public uint Loops;
        public WaveHeader* Next;
        public nuint Reserved;
    }

    [LibraryImport("winmm.dll")]
    private static partial int waveOutOpen(nint* handle, uint device, WaveFormat* format, nint callback, nint instance, uint flags);

    [LibraryImport("winmm.dll")]
    private static partial int waveOutPrepareHeader(nint handle, WaveHeader* header, uint size);

    [LibraryImport("winmm.dll")]
    private static partial int waveOutUnprepareHeader(nint handle, WaveHeader* header, uint size);

    [LibraryImport("winmm.dll")]
    private static partial int waveOutWrite(nint handle, WaveHeader* header, uint size);

    [LibraryImport("winmm.dll")]
    private static partial int waveOutReset(nint handle);

    [LibraryImport("winmm.dll")]
    private static partial int waveOutClose(nint handle);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid classId, void* outer, int context, in Guid interfaceId, void** instance);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(void* reserved, uint coinit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();
}
