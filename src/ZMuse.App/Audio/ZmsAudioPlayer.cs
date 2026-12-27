using NAudio.Wave;
using ZMuse.Core.ZMusic;

namespace ZMuse.App.Audio;

/// <summary>
/// NAudio (WaveOutEvent) を用いて ZmsV2Engine の音声をリアルタイム再生するプレイヤー。
/// </summary>
public sealed class ZmsAudioPlayer : IDisposable
{
    private const int DefaultSampleRate = 44100;
    private const int DefaultChannels = 2;

    private readonly ZmsV2Engine _engine = new();
    private readonly object _stateSync = new();
    private WaveOutEvent? _waveOut;
    private EngineWaveProvider? _provider;

    private double _playbackSpeed = 1.0;
    private bool _isPlaying;

    /// <summary>再生中かどうか（出力バッファの再生完了または手動停止まで true）。</summary>
    public bool IsPlaying
    {
        get
        {
            lock (_stateSync)
            {
                return _isPlaying;
            }
        }
    }

    /// <summary>再生速度倍率（0.125 = 1/8x 〜 16.0）。</summary>
    public double PlaybackSpeed
    {
        get => Volatile.Read(ref _playbackSpeed);
        set => Volatile.Write(ref _playbackSpeed, Math.Clamp(value, 0.125, 16.0));
    }

    /// <summary>現在の再生位置（秒）。</summary>
    public double PositionSeconds => _engine.PositionSeconds;

    /// <summary>現在のループ回数（0-based）。</summary>
    public uint CurrentLoop => _engine.CurrentLoop;

    /// <summary>スナップショット保持数。</summary>
    public int SnapshotCount => _engine.SnapshotCount;

    /// <summary>現在の ZMD 情報。</summary>
    public ZmdInfo? CurrentZmdInfo => _engine.CurrentZmdInfo;

    /// <summary>再生停止時（曲末到達や手動停止）に発生するイベント。</summary>
    public event EventHandler? PlaybackEnded;

    /// <summary>
    /// コンパイル済み ZMD をロードしてリアルタイム再生を開始する。
    /// </summary>
    public void Play(
        byte[] zmdBytes,
        string baseDir,
        string zmusicXPath,
        ZmsSourceMap? sourceMap,
        bool pcm8PolyMode,
        int startTrackIndex = -1,
        int startZmdOffset = -1,
        string? zmusicEnvPaths = null)
    {
        Stop();

        lock (_stateSync)
        {
            _engine.LoadAndPlay(zmdBytes, baseDir, zmusicXPath, sourceMap, pcm8PolyMode, DefaultSampleRate, zmusicEnvPaths);

            if (startTrackIndex >= 0 && startZmdOffset >= 0)
            {
                var skipRes = _engine.SkipToZmdOffset(startTrackIndex, startZmdOffset);
                if (!skipRes.Reached)
                {
                    // 到達不能だった場合は先頭（0秒）へ即座に戻して再生
                    _engine.SeekToSeconds(0.0);
                }
            }

            _provider = new EngineWaveProvider(_engine, () => PlaybackSpeed);
            _waveOut = new WaveOutEvent
            {
                DesiredLatency = 90,
                NumberOfBuffers = 3
            };
            _waveOut.PlaybackStopped += OnWaveOutStopped;
            _waveOut.Init(_provider);
            _isPlaying = true;
            _waveOut.Play();
        }
    }

    /// <summary>
    /// 再生を停止する。
    /// </summary>
    public void Stop()
    {
        WaveOutEvent? wo;
        lock (_stateSync)
        {
            _isPlaying = false;
            wo = _waveOut;
            _waveOut = null;
            _provider = null;
        }

        if (wo != null)
        {
            wo.PlaybackStopped -= OnWaveOutStopped;
            try
            {
                wo.Stop();
            }
            catch
            {
                // 終了済みデバイスでの例外は無視
            }
            wo.Dispose();
        }

        _engine.Stop();
    }

    /// <summary>
    /// 現在位置からの相対シーク（例: -5.0 で 5 秒戻る、+5.0 で 5 秒進む）。
    /// </summary>
    public SeekResult? SeekRelative(double deltaSeconds)
    {
        if (!IsPlaying && !_engine.IsLoaded) return null;
        double target = Math.Max(0.0, _engine.PositionSeconds + deltaSeconds);
        return _engine.SeekToSeconds(target);
    }

    /// <summary>
    /// FM / PCM8 各チャンネルのミュート状態を一括更新する。
    /// </summary>
    public void SetChannelMutes(ReadOnlySpan<bool> fmMuted, ReadOnlySpan<bool> pcm8Muted)
    {
        _engine.SetChannelMutes(fmMuted, pcm8Muted);
    }

    /// <summary>
    /// 全アクティブトラックの現在状態を取得する。
    /// </summary>
    public List<TrackRuntimeState> GetTrackStates()
    {
        return _engine.GetTrackStates();
    }

    /// <summary>
    /// FM 1〜8ch / PCM8 1〜8ch の計 16 チャンネル分のリアルタイム発音モニタ状態を取得する。
    /// </summary>
    public ChannelMonitorState[] GetChannelMonitorStates()
    {
        return _engine.GetChannelMonitorStates();
    }

    private void OnWaveOutStopped(object? sender, StoppedEventArgs e)
    {
        bool shouldNotify = false;
        lock (_stateSync)
        {
            // 古い WaveOutEvent インスタンスからの遅延通知は無視する
            if (_isPlaying && ReferenceEquals(sender, _waveOut))
            {
                _isPlaying = false;
                shouldNotify = true;
            }
        }
        if (shouldNotify)
        {
            PlaybackEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        Stop();
        _engine.Dispose();
    }

    private sealed class EngineWaveProvider : IWaveProvider
    {
        private readonly ZmsV2Engine _engine;
        private readonly Func<double> _getSpeed;
        private short[] _sampleBuf = Array.Empty<short>();

        public WaveFormat WaveFormat { get; } = new(DefaultSampleRate, 16, DefaultChannels);

        public EngineWaveProvider(ZmsV2Engine engine, Func<double> getSpeed)
        {
            _engine = engine;
            _getSpeed = getSpeed;
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            // エンジンが演奏終了していたら 0 を返し、NAudio にストリーム終端を通知する
            // （これにより直前バッファの再生完了後に WaveOutEvent.PlaybackStopped が発火する）
            if (_engine.Stopped)
            {
                return 0;
            }

            int totalShorts = count / 2;
            int frames = totalShorts / DefaultChannels;
            if (frames <= 0)
            {
                Array.Clear(buffer, offset, count);
                return count;
            }

            if (_sampleBuf.Length < frames * DefaultChannels)
            {
                _sampleBuf = new short[frames * DefaultChannels];
            }

            _engine.RenderSamples(_sampleBuf, frames, _getSpeed());
            Buffer.BlockCopy(_sampleBuf, 0, buffer, offset, frames * DefaultChannels * 2);

            int writtenBytes = frames * DefaultChannels * 2;
            if (writtenBytes < count)
            {
                Array.Clear(buffer, offset + writtenBytes, count - writtenBytes);
            }
            return count;
        }
    }
}
