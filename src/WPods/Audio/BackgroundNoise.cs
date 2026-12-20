using WPods.Core;

namespace WPods.Audio;

/// <summary>
/// The generated Background sounds (ported from PodControl): infinite stereo sources, about -18 dBFS before the user
/// volume. Output is always finite and clamped to -1..+1. Not thread-safe; one instance per playback thread.
/// </summary>
internal abstract class BackgroundNoise
{
    private long _frame;

    protected BackgroundNoise(int sampleRate)
    {
        SampleRate = Math.Max(8000, sampleRate);
    }

    protected int SampleRate { get; }

    public static BackgroundNoise Create(BackgroundSound sound, int sampleRate) => sound switch
    {
        BackgroundSound.White => new WhiteNoise(sampleRate),
        BackgroundSound.Brown => new BrownNoise(sampleRate),
        BackgroundSound.Rain => new RainNoise(sampleRate),
        BackgroundSound.Ocean => new OceanNoise(sampleRate),
        _ => new PinkNoise(sampleRate),
    };

    /// <summary>Fills interleaved stereo frames (L, R, L, R, ...).</summary>
    public void Fill(Span<float> frames)
    {
        for (int i = 0; i + 1 < frames.Length; i += 2)
        {
            frames[i] = Sanitise(Next(0, _frame));
            frames[i + 1] = Sanitise(Next(1, _frame));
            _frame++;
        }
    }

    /// <summary>One sample for the given channel at the given frame index.</summary>
    protected abstract float Next(int channel, long frame);

    // Uniform in -1..+1.
    protected static double White(Random random) => (random.NextDouble() * 2.0) - 1.0;

    private static float Sanitise(float value) => float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f;
}

/// <summary>
/// Independent left/right uniform noise. All its energy is in the treble the ear weights most, so it is levelled by
/// perceived loudness (K-weighted, BS.1770) to about -16 LUFS like the other sounds, not by RMS (it sits near -22 dBFS).
/// </summary>
internal sealed class WhiteNoise(int sampleRate) : BackgroundNoise(sampleRate)
{
    private const double HalfWidth = 0.1346;
    private readonly Random _random = new();

    protected override float Next(int channel, long frame) => (float)(White(_random) * HalfWidth);
}

/// <summary>Pink noise via the refined Paul Kellet filter: one-pole sections giving -3 dB/octave.</summary>
internal sealed class PinkNoise(int sampleRate) : BackgroundNoise(sampleRate)
{
    private const double InputHalfWidth = 0.2181;
    private const double OutputGain = 0.30;
    private readonly Random _random = new();
    private readonly double[] _b = new double[2 * 7];

    protected override float Next(int channel, long frame)
    {
        double white = White(_random) * InputHalfWidth;
        Span<double> b = _b.AsSpan(channel * 7, 7);
        b[0] = (0.99886 * b[0]) + (white * 0.0555179);
        b[1] = (0.99332 * b[1]) + (white * 0.0750759);
        b[2] = (0.96900 * b[2]) + (white * 0.1538520);
        b[3] = (0.86650 * b[3]) + (white * 0.3104856);
        b[4] = (0.55000 * b[4]) + (white * 0.5329522);
        b[5] = (-0.7616 * b[5]) - (white * 0.0168980);
        double pink = b[0] + b[1] + b[2] + b[3] + b[4] + b[5] + b[6] + (white * 0.5362);
        b[6] = white * 0.115926;
        return (float)(pink * OutputGain);
    }
}

/// <summary>Brown noise: a leaky integrator (pole 0.98039) giving -6 dB/octave with a corner near 150 Hz.</summary>
internal sealed class BrownNoise(int sampleRate) : BackgroundNoise(sampleRate)
{
    private const double InputHalfWidth = 0.5;
    private const double Pole = 0.98039;
    private const double InputGain = 0.019608;
    private const double OutputGain = 4.4;
    private readonly Random _random = new();
    private readonly double[] _value = new double[2];

    protected override float Next(int channel, long frame)
    {
        _value[channel] = (Pole * _value[channel]) + (InputGain * White(_random) * InputHalfWidth);
        return (float)(_value[channel] * OutputGain);
    }
}

/// <summary>
/// Rain: a filtered-noise bed (low rumble plus high hiss), dense droplet transients and a slow intensity drift. Each
/// droplet is a burst of noise through a falling band-pass, never a sine: a fixed-pitch decaying tone reads as a wind
/// chime, not rain.
/// </summary>
internal sealed class RainNoise : BackgroundNoise
{
    private const int MaxDropletsPerChannel = 24;
    private const double DropletProbability = 0.0040;
    private const double OutputGain = 0.72;
    // State-variable filter damping: 1.0 is a wide, unpitched band.
    private const double DropletDamping = 1.0;

    private readonly Random _random = new();
    private readonly Droplet[][] _droplets = [new Droplet[MaxDropletsPerChannel], new Droplet[MaxDropletsPerChannel]];
    private readonly double[] _bedLow = new double[2];
    private readonly double[] _bedHigh = new double[2];

    public RainNoise(int sampleRate)
        : base(sampleRate)
    {
    }

    protected override float Next(int channel, long frame)
    {
        double white = White(_random);
        // Rumble bed: one-pole low-pass near 380 Hz; hiss bed: what a second low-pass leaves of the high band.
        _bedLow[channel] += 0.05 * (white - _bedLow[channel]);
        _bedHigh[channel] += 0.15 * (white - _bedHigh[channel]);
        double bed = (_bedLow[channel] * 0.55) + ((white - _bedHigh[channel]) * 0.22);

        if (_random.NextDouble() < DropletProbability)
        {
            Spawn(_droplets[channel]);
        }

        double droplets = 0;
        Droplet[] pool = _droplets[channel];
        for (int i = 0; i < pool.Length; i++)
        {
            ref Droplet drop = ref pool[i];
            if (!drop.Active)
            {
                continue;
            }
            // Chamberlin state-variable band-pass driven by noise; the centre falls as the burst decays.
            drop.Low += drop.Factor * drop.Band;
            double high = White(_random) - drop.Low - (DropletDamping * drop.Band);
            drop.Band += drop.Factor * high;
            droplets += drop.Band * drop.Envelope * drop.Amplitude;
            drop.Factor = Math.Max(drop.MinFactor, drop.Factor * drop.FactorSweep);
            drop.Envelope *= drop.Decay;
            if (drop.Envelope < 0.0005)
            {
                drop.Active = false;
            }
        }

        // Very slow intensity drift, decorrelated between the channels.
        double t = frame / (double)SampleRate;
        double intensity = 0.82 + (0.18 * Math.Sin((2.0 * Math.PI * 0.05 * t) + (channel * 1.7)));
        return (float)((bed + droplets) * intensity * OutputGain);
    }

    private void Spawn(Droplet[] pool)
    {
        int slot = Array.FindIndex(pool, static d => !d.Active);
        if (slot < 0)
        {
            // All busy: replace the quietest burst.
            double quietest = double.MaxValue;
            for (int i = 0; i < pool.Length; i++)
            {
                double level = pool[i].Envelope * pool[i].Amplitude;
                if (level < quietest)
                {
                    quietest = level;
                    slot = i;
                }
            }
        }

        double decaySeconds = 0.010 + (_random.NextDouble() * 0.022);
        // Band-pass centre as the coefficient F = 2 sin(pi f / fs), starting between 900 Hz and 4.2 kHz.
        double startHz = 900.0 + (_random.NextDouble() * 3300.0);
        double startFactor = Math.Min(1.78, 2.0 * Math.Sin(Math.PI * startHz / SampleRate));
        double endFactor = startFactor * 0.45;
        // Audible for about 7.6 time constants; the centre sweeps down over that span so it never reads as a pitch.
        double burstSamples = Math.Max(1.0, 7.6 * SampleRate * decaySeconds);

        pool[slot] = new Droplet
        {
            Active = true,
            Factor = startFactor,
            MinFactor = endFactor,
            FactorSweep = Math.Pow(endFactor / startFactor, 1.0 / burstSamples),
            Envelope = 1.0,
            Decay = Math.Exp(-1.0 / (SampleRate * decaySeconds)),
            Amplitude = 0.05 + (_random.NextDouble() * 0.12),
        };
    }

    private struct Droplet
    {
        public bool Active;
        public double Low;
        public double Band;
        public double Factor;
        public double MinFactor;
        public double FactorSweep;
        public double Envelope;
        public double Decay;
        public double Amplitude;
    }
}

/// <summary>
/// Surf: a low roar (noise through two one-pole low-passes near 300 Hz), a high-band foam layer and a swell near
/// 0.045 Hz (one wave about every 22 s); the per-channel phase offset gives the stereo width. The roar sits in the
/// audible bass on purpose: an infrasonic rumble adds level the ear cannot hear, which made Ocean sound far quieter
/// than the other sounds at the same volume.
/// </summary>
internal sealed class OceanNoise(int sampleRate) : BackgroundNoise(sampleRate)
{
    // Matches the perceived loudness (K-weighted, BS.1770) of Pink, Brown and Rain, about -16 LUFS.
    private const double OutputGain = 1.07;
    private const double RoarHz = 300;
    private readonly Random _random = new();
    private readonly double _roarCoefficient = 1 - Math.Exp(-2 * Math.PI * RoarHz / Math.Max(8000, sampleRate));
    private readonly double[] _roar1 = new double[2];
    private readonly double[] _roar2 = new double[2];
    private readonly double[] _foamBand = new double[2];

    protected override float Next(int channel, long frame)
    {
        double white = White(_random);
        double t = frame / (double)SampleRate;
        // The trough is much quieter than the crest: that contrast reads as surf rather than steady hiss.
        double swell = (Math.Sin((2.0 * Math.PI * 0.045 * t) + (channel * 0.9)) + 1.0) * 0.5;
        double surfShape = Math.Pow(swell, 2.5);

        _roar1[channel] += _roarCoefficient * (white - _roar1[channel]);
        _roar2[channel] += _roarCoefficient * (_roar1[channel] - _roar2[channel]);
        _foamBand[channel] += 0.45 * (white - _foamBand[channel]);
        double foam = (white - _foamBand[channel]) * surfShape * 0.35;
        double envelope = 0.15 + (0.85 * swell);
        return (float)(((_roar2[channel] * 2.2) + foam) * envelope * OutputGain);
    }
}
