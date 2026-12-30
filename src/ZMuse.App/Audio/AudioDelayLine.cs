namespace ZMuse.App.Audio;

/// <summary>
/// 16bit サンプル列を一定サンプル数だけ遅らせる。
/// MIDI 音源の発音遅れに FM / PCM を合わせるために使用する。
/// </summary>
internal sealed class AudioDelayLine
{
    private readonly short[] _ring;
    private int _position;

    public AudioDelayLine(int delaySamples) => _ring = new short[Math.Max(0, delaySamples)];

    /// <summary>遅延サンプル数。</summary>
    public int Length => _ring.Length;

    /// <summary>先頭から count サンプルを、遅延させた内容に置き換える。</summary>
    public void Process(short[] samples, int count)
    {
        if (_ring.Length == 0) return;
        for (int i = 0; i < count; i++)
        {
            (samples[i], _ring[_position]) = (_ring[_position], samples[i]);
            if (++_position == _ring.Length) _position = 0;
        }
    }
}
