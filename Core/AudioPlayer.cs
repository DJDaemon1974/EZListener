using NAudio.Wave;

namespace EZListener.Core;

public enum PlayState { Stopped, Connecting, Playing, Paused, Error }

/// <summary>
/// Plays an HTTP(S) audio address - the live station stream or a podcast file - through Media
/// Foundation, and measures the sample peak of what is being played.
/// </summary>
public sealed class AudioPlayer : IDisposable
{
    private readonly object _gate = new();
    private MediaFoundationReader? _reader;
    private IWavePlayer? _output;
    private MeterProvider? _meter;
    private int _generation;
    private float _volume = 0.8f;

    public PlayState State { get; private set; } = PlayState.Stopped;
    public string ErrorText { get; private set; } = "";
    public bool IsLive { get; private set; }
    public string Url { get; private set; } = "";

    /// <summary>State changed. Raised on an arbitrary thread.</summary>
    public event Action? StateChanged;

    /// <summary>Playback ended by itself: the stream dropped (live) or the file finished. Arbitrary thread.</summary>
    public event Action<bool>? Ended;   // argument: reachedEnd

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            var m = _meter;
            if (m is not null) m.Volume = _volume;
        }
    }

    public TimeSpan Position
    {
        get { lock (_gate) { return _reader?.CurrentTime ?? TimeSpan.Zero; } }
    }

    public TimeSpan Duration
    {
        get { lock (_gate) { return _reader is null || IsLive ? TimeSpan.Zero : _reader.TotalTime; } }
    }

    public void Play(string url, bool live)
    {
        Teardown();
        int gen;
        lock (_gate)
        {
            gen = ++_generation;
            Url = url;
            IsLive = live;
            ErrorText = "";
        }
        SetState(PlayState.Connecting);

        // A live stream must start from what is on air now. Media Foundation's network source
        // keeps a cache keyed by the address, and a reopened stream could otherwise begin with
        // audio from the last session - correct titles over old sound. A new address per
        // connection never matches a cache entry. (Url keeps the station's own address.)
        var source = live ? FreshAddress(url) : url;

        // Opening a network source blocks until the first data arrives, so it runs off the UI thread.
        Task.Run(() =>
        {
            MediaFoundationReader? reader = null;
            IWavePlayer? output = null;
            try
            {
                reader = new MediaFoundationReader(source);
                var meter = new MeterProvider(reader.ToSampleProvider()) { Volume = _volume };
                output = new WaveOut();
                output.PlaybackStopped += (_, e) => OnPlaybackStopped(gen, e);
                output.Init(meter);

                lock (_gate)
                {
                    if (gen != _generation) throw new OperationCanceledException();
                    _reader = reader;
                    _output = output;
                    _meter = meter;
                }
                output.Play();
                SetState(PlayState.Playing, gen);
            }
            catch (OperationCanceledException)
            {
                output?.Dispose();
                reader?.Dispose();
            }
            catch (Exception e)
            {
                output?.Dispose();
                reader?.Dispose();
                lock (_gate)
                {
                    if (gen != _generation) return;
                    ErrorText = Simplify(e);
                }
                SetState(PlayState.Error, gen);
            }
        });
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_output is null || State != PlayState.Playing || IsLive) return;
            _output.Pause();
        }
        SetState(PlayState.Paused);
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_output is null || State != PlayState.Paused) return;
            _output.Play();
        }
        SetState(PlayState.Playing);
    }

    public void Stop()
    {
        Teardown();
        SetState(PlayState.Stopped);
    }

    public void Seek(TimeSpan position)
    {
        lock (_gate)
        {
            if (_reader is null || IsLive) return;
            var total = _reader.TotalTime;
            if (total <= TimeSpan.Zero) return;
            if (position < TimeSpan.Zero) position = TimeSpan.Zero;
            if (position > total - TimeSpan.FromSeconds(1)) position = total - TimeSpan.FromSeconds(1);
            _reader.CurrentTime = position;
        }
    }

    /// <summary>Loudness of what has been played since the last reset; null when nothing plays.</summary>
    public LoudnessFigures? Loudness => _meter?.Loudness.Snapshot();

    /// <summary>A new track is being heard: the loudness figures start over.</summary>
    public void ResetLoudness() => _meter?.Loudness.RequestReset();

    /// <summary>The highest sample magnitude per channel since the last call (linear, 0..1+).</summary>
    public (float Left, float Right) TakePeaks()
    {
        var m = _meter;
        return m is null || State != PlayState.Playing ? (0f, 0f) : m.TakePeaks();
    }

    private void OnPlaybackStopped(int gen, StoppedEventArgs e)
    {
        bool reachedEnd;
        lock (_gate)
        {
            if (gen != _generation) return;   // we stopped it ourselves
            reachedEnd = !IsLive && e.Exception is null && _reader is not null &&
                         _reader.TotalTime > TimeSpan.Zero &&
                         _reader.CurrentTime >= _reader.TotalTime - TimeSpan.FromSeconds(3);
            if (e.Exception is not null) ErrorText = Simplify(e.Exception);
        }
        Teardown(alreadyStopped: true);
        SetState(reachedEnd || IsLive ? PlayState.Stopped : (ErrorText.Length > 0 ? PlayState.Error : PlayState.Stopped));
        Ended?.Invoke(reachedEnd);
    }

    private static string FreshAddress(string url) =>
        url + (url.Contains('?') ? "&" : "?") + "nocache=" + DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Drops the output and the reader, and with them every buffered sample: nothing of this
    /// session is heard after it, and the next Play opens a new connection.
    /// </summary>
    private void Teardown(bool alreadyStopped = false)
    {
        MediaFoundationReader? reader;
        IWavePlayer? output;
        lock (_gate)
        {
            _generation++;
            reader = _reader;
            output = _output;
            _reader = null;
            _output = null;
            _meter = null;
        }
        if (reader is null && output is null) return;

        // Silence at once, so the old buffers cannot overlap a new start. (Not from inside
        // PlaybackStopped: the device has stopped already, and Stop would wait for that thread.)
        if (!alreadyStopped)
        {
            try { output?.Stop(); } catch (Exception) { /* device already gone */ }
        }

        // Closing a network source can take a moment; never make the UI wait for it.
        Task.Run(() =>
        {
            try { output?.Dispose(); } catch (Exception) { }
            try { reader?.Dispose(); } catch (Exception) { }
        });
    }

    private void SetState(PlayState state, int gen = -1)
    {
        lock (_gate)
        {
            if (gen >= 0 && gen != _generation) return;
            if (State == state) return;
            State = state;
        }
        StateChanged?.Invoke();
    }

    private static string Simplify(Exception e)
    {
        var text = e.Message.Trim();
        var cut = text.IndexOf('\n');
        return cut > 0 ? text[..cut].Trim() : text;
    }

    public void Dispose() => Teardown();

    /// <summary>Applies the volume; measures the per-channel sample peak and the loudness of the signal before it.</summary>
    private sealed class MeterProvider(ISampleProvider source) : ISampleProvider
    {
        private readonly int _channels = Math.Max(1, source.WaveFormat.Channels);
        private float _left, _right;
        private readonly object _peakGate = new();

        public float Volume { get; set; } = 1f;
        public WaveFormat WaveFormat => source.WaveFormat;
        public LoudnessMeter Loudness { get; } = new(source.WaveFormat.SampleRate, source.WaveFormat.Channels);

        public int Read(Span<float> buffer)
        {
            var read = source.Read(buffer);
            Loudness.Process(buffer[..read]);
            float l = 0, r = 0;
            var vol = Volume;
            for (var i = 0; i < read; i++)
            {
                var a = Math.Abs(buffer[i]);
                if (_channels == 1 || i % _channels == 0) { if (a > l) l = a; }
                else if (i % _channels == 1) { if (a > r) r = a; }
                buffer[i] *= vol;
            }
            if (_channels == 1) r = l;
            lock (_peakGate)
            {
                if (l > _left) _left = l;
                if (r > _right) _right = r;
            }
            return read;
        }

        public (float, float) TakePeaks()
        {
            lock (_peakGate)
            {
                var p = (_left, _right);
                _left = 0;
                _right = 0;
                return p;
            }
        }
    }
}
