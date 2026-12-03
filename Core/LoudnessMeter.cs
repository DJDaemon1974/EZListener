namespace EZListener.Core;

/// <summary>Loudness figures of what has been heard of the current track; null = not enough audio yet.</summary>
public sealed record LoudnessFigures(double? Lufs, double? Lra, double? Dr, double? TruePeak, double Seconds);

/// <summary>
/// Measures the decoded signal as it is played: integrated loudness (ITU-R BS.1770-4 / EBU R128),
/// loudness range (EBU Tech 3342), the TT dynamic range (DR) and true peak (4x oversampled). Process runs on the audio thread; Snapshot and RequestReset on any thread.
/// </summary>
public sealed class LoudnessMeter
{
    private const double AbsoluteGate = -70.0;

    private readonly object _gate = new();
    private readonly int _channels;
    private readonly double[] _weights;
    private readonly Biquad[] _shelf, _highPass;

    // 100 ms steps: the momentary block is the last 4, the short-term block the last 30.
    private readonly int _stepLength;
    private readonly double[] _steps = new double[30];
    private int _stepCount, _stepFill;
    private double _stepSum;
    private readonly List<double> _blocks = [];        // 400 ms mean squares, for LUFS
    private readonly List<double> _shortTerm = [];     // 3 s mean squares, for LRA

    // DR: 3 s blocks per channel.
    private readonly int _drLength;
    private readonly double[] _drSquares, _drPeaks;
    private int _drFill;
    private readonly List<double>[] _drBlockRms, _drBlockPeak;

    // True peak: polyphase interpolation filter.
    private readonly int _factor;
    private readonly int _tapsPerPhase;
    private readonly double[] _taps;
    private readonly double[][] _history;
    private int _historyAt;

    private double _truePeak;
    private long _frames;
    private readonly int _sampleRate;
    private volatile bool _resetRequested;

    public LoudnessMeter(int sampleRate, int channels)
    {
        _sampleRate = Math.Max(8000, sampleRate);
        _channels = Math.Max(1, channels);

        _weights = new double[_channels];
        for (var c = 0; c < _channels; c++)
            _weights[c] = _channels == 6 ? c switch { 3 => 0.0, 4 or 5 => 1.41, _ => 1.0 } : 1.0;

        _shelf = new Biquad[_channels];
        _highPass = new Biquad[_channels];
        for (var c = 0; c < _channels; c++)
            (_shelf[c], _highPass[c]) = KWeighting(_sampleRate);

        _stepLength = _sampleRate / 10;
        _drLength = _sampleRate * 3;
        _drSquares = new double[_channels];
        _drPeaks = new double[_channels];
        _drBlockRms = new List<double>[_channels];
        _drBlockPeak = new List<double>[_channels];
        for (var c = 0; c < _channels; c++)
        {
            _drBlockRms[c] = [];
            _drBlockPeak[c] = [];
        }

        _factor = _sampleRate < 96000 ? 4 : _sampleRate < 192000 ? 2 : 1;
        _tapsPerPhase = 12;
        _taps = InterpolationFilter(_factor, _tapsPerPhase);
        _history = new double[_channels][];
        for (var c = 0; c < _channels; c++) _history[c] = new double[_tapsPerPhase];
    }

    /// <summary>Starts over at the next block of audio (a new track is being heard).</summary>
    public void RequestReset() => _resetRequested = true;

    public void Process(ReadOnlySpan<float> interleaved)
    {
        lock (_gate)
        {
            if (_resetRequested)
            {
                _resetRequested = false;
                ResetLocked();
            }

            var frames = interleaved.Length / _channels;
            for (var f = 0; f < frames; f++)
            {
                var weighted = 0.0;
                var at = _historyAt;
                _historyAt = (_historyAt + 1) % _tapsPerPhase;

                for (var c = 0; c < _channels; c++)
                {
                    double x = interleaved[f * _channels + c];
                    var a = Math.Abs(x);

                    // DR block.
                    if (a > _drPeaks[c]) _drPeaks[c] = a;
                    _drSquares[c] += x * x;

                    // K-weighted energy.
                    var k = _highPass[c].Next(_shelf[c].Next(x));
                    weighted += _weights[c] * k * k;

                    // True peak: every interpolated phase between this sample and the last ones.
                    if (_factor > 1)
                    {
                        var h = _history[c];
                        h[at] = x;
                        for (var p = 0; p < _factor; p++)
                        {
                            var y = 0.0;
                            for (var t = 0; t < _tapsPerPhase; t++)
                                y += _taps[t * _factor + p] * h[(at - t + _tapsPerPhase) % _tapsPerPhase];
                            y = Math.Abs(y);
                            if (y > _truePeak) _truePeak = y;
                        }
                    }
                    if (a > _truePeak) _truePeak = a;
                }

                _stepSum += weighted;
                if (++_stepFill == _stepLength) CloseStep();

                if (++_drFill == _drLength) CloseDrBlock();
                _frames++;
            }
        }
    }

    public LoudnessFigures Snapshot()
    {
        double[] blocks, shortTerm;
        double[][] drRms, drPeak;
        double truePeak, seconds;
        lock (_gate)
        {
            if (_resetRequested) return new LoudnessFigures(null, null, null, null, 0);
            blocks = [.. _blocks];
            shortTerm = [.. _shortTerm];
            drRms = _drBlockRms.Select(l => l.ToArray()).ToArray();
            drPeak = _drBlockPeak.Select(l => l.ToArray()).ToArray();
            truePeak = _truePeak;
            seconds = _frames / (double)_sampleRate;
        }

        return new LoudnessFigures(
            Integrated(blocks, relativeGate: -10.0),
            Range(shortTerm),
            DynamicRange(drRms, drPeak),
            ToDb(truePeak),
            seconds);
    }

    // ------------------------------------------------------------------ steps

    private void CloseStep()
    {
        _steps[_stepCount % _steps.Length] = _stepSum / _stepLength;
        _stepCount++;
        _stepSum = 0;
        _stepFill = 0;

        if (_stepCount >= 4) _blocks.Add(MeanOfLastSteps(4));
        if (_stepCount >= 30) _shortTerm.Add(MeanOfLastSteps(30));
    }

    private double MeanOfLastSteps(int n)
    {
        var sum = 0.0;
        for (var i = 1; i <= n; i++) sum += _steps[(_stepCount - i) % _steps.Length];
        return sum / n;
    }

    private void CloseDrBlock()
    {
        for (var c = 0; c < _channels; c++)
        {
            _drBlockRms[c].Add(Math.Sqrt(2.0 * _drSquares[c] / _drLength));
            _drBlockPeak[c].Add(_drPeaks[c]);
            _drSquares[c] = 0;
            _drPeaks[c] = 0;
        }
        _drFill = 0;
    }

    private void ResetLocked()
    {
        for (var c = 0; c < _channels; c++)
        {
            _shelf[c].Clear();
            _highPass[c].Clear();
            Array.Clear(_history[c]);
            _drBlockRms[c].Clear();
            _drBlockPeak[c].Clear();
        }
        Array.Clear(_drSquares);
        Array.Clear(_drPeaks);
        Array.Clear(_steps);
        _blocks.Clear();
        _shortTerm.Clear();
        _stepCount = _stepFill = _drFill = 0;
        _stepSum = 0;
        _truePeak = 0;
        _frames = 0;
    }

    // ---------------------------------------------------------------- figures

    private static double Loudness(double meanSquare) => -0.691 + 10.0 * Math.Log10(meanSquare);

    /// <summary>BS.1770 gating: absolute -70 LUFS, then relative to the loudness of what passed.</summary>
    private static double? Integrated(double[] blocks, double relativeGate)
    {
        var passed = blocks.Where(z => z > 0 && Loudness(z) > AbsoluteGate).ToArray();
        if (passed.Length == 0) return null;
        var gate = Loudness(passed.Average()) + relativeGate;
        var kept = passed.Where(z => Loudness(z) > gate).ToArray();
        return kept.Length == 0 ? null : Loudness(kept.Average());
    }

    /// <summary>EBU Tech 3342: short-term loudness gated at -70 LUFS and -20 LU, 10th to 95th percentile.</summary>
    private static double? Range(double[] shortTerm)
    {
        var passed = shortTerm.Where(z => z > 0 && Loudness(z) > AbsoluteGate).ToArray();
        if (passed.Length < 2) return null;
        var gate = Loudness(passed.Average()) - 20.0;
        var kept = passed.Select(Loudness).Where(l => l > gate).Order().ToArray();
        if (kept.Length < 2) return null;
        double At(double p) => kept[(int)Math.Round((kept.Length - 1) * p)];
        return At(0.95) - At(0.10);
    }

    /// <summary>
    /// TT dynamic range: per channel, the second-highest 3 s block peak against the RMS of the
    /// loudest 20 % of the blocks, averaged over the channels.
    /// </summary>
    private static double? DynamicRange(double[][] rms, double[][] peaks)
    {
        var values = new List<double>();
        for (var c = 0; c < rms.Length; c++)
        {
            var n = rms[c].Length;
            if (n == 0) continue;
            var sortedPeaks = peaks[c].OrderDescending().ToArray();
            var peak = sortedPeaks.Length > 1 ? sortedPeaks[1] : sortedPeaks[0];
            var top = Math.Max(1, (int)(n * 0.2));
            var loud = rms[c].OrderDescending().Take(top).ToArray();
            var rmsTop = Math.Sqrt(loud.Sum(r => r * r) / loud.Length);
            if (peak <= 0 || rmsTop <= 0) continue;
            values.Add(20.0 * Math.Log10(peak / rmsTop));
        }
        return values.Count == 0 ? null : values.Average();
    }

    private static double? ToDb(double linear) => linear <= 1e-9 ? null : 20.0 * Math.Log10(linear);

    // ---------------------------------------------------------------- filters

    /// <summary>The two BS.1770 pre-filters (high shelf, then high pass) for any sample rate.</summary>
    private static (Biquad, Biquad) KWeighting(double fs)
    {
        var f0 = 1681.974450955533;
        var g = 3.999843853973347;
        var q = 0.7071752369554196;
        var k = Math.Tan(Math.PI * f0 / fs);
        var vh = Math.Pow(10.0, g / 20.0);
        var vb = Math.Pow(vh, 0.4996667741545416);
        var a0 = 1.0 + k / q + k * k;
        var shelf = new Biquad(
            (vh + vb * k / q + k * k) / a0, 2.0 * (k * k - vh) / a0, (vh - vb * k / q + k * k) / a0,
            2.0 * (k * k - 1.0) / a0, (1.0 - k / q + k * k) / a0);

        f0 = 38.13547087602444;
        q = 0.5003270373238773;
        k = Math.Tan(Math.PI * f0 / fs);
        a0 = 1.0 + k / q + k * k;
        var highPass = new Biquad(1.0, -2.0, 1.0, 2.0 * (k * k - 1.0) / a0, (1.0 - k / q + k * k) / a0);
        return (shelf, highPass);
    }

    /// <summary>A Hann-windowed sinc low pass for upsampling by the factor, laid out for polyphase use.</summary>
    private static double[] InterpolationFilter(int factor, int tapsPerPhase)
    {
        var n = factor * tapsPerPhase;
        var taps = new double[n];
        var centre = (n - 1) / 2.0;
        for (var i = 0; i < n; i++)
        {
            var t = (i - centre) / factor;
            var sinc = Math.Abs(t) < 1e-12 ? 1.0 : Math.Sin(Math.PI * t) / (Math.PI * t);
            var window = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * (i + 0.5) / n);
            taps[i] = sinc * window;
        }
        // Each phase on its own must pass a constant signal unchanged.
        for (var p = 0; p < factor; p++)
        {
            var sum = 0.0;
            for (var t = 0; t < tapsPerPhase; t++) sum += taps[t * factor + p];
            for (var t = 0; t < tapsPerPhase; t++) taps[t * factor + p] /= sum;
        }
        return taps;
    }

    private struct Biquad(double b0, double b1, double b2, double a1, double a2)
    {
        private double _z1, _z2;

        public double Next(double x)
        {
            var y = b0 * x + _z1;
            _z1 = b1 * x - a1 * y + _z2;
            _z2 = b2 * x - a2 * y;
            return y;
        }

        public void Clear() => _z1 = _z2 = 0;
    }
}
