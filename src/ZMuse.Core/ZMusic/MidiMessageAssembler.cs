#nullable enable
namespace ZMuse.Core.ZMusic;

/// <summary>
/// MIDI ボードへ 1 バイトずつ書き込まれるデータを MIDI メッセージに組み立てる。
/// ZMUSIC はランニングステータスを使うため、直前のステータスバイトを保持する。
/// </summary>
internal sealed class MidiMessageAssembler
{
    internal sealed record State(byte[] Buffer, byte RunningStatus);

    private readonly List<byte> _buffer = new();
    private byte _runningStatus;

    public void Reset()
    {
        _buffer.Clear();
        _runningStatus = 0;
    }

    public State Capture() => new(_buffer.ToArray(), _runningStatus);

    public void Restore(State state)
    {
        _buffer.Clear();
        _buffer.AddRange(state.Buffer);
        _runningStatus = state.RunningStatus;
    }

    /// <summary>1 バイト入力し、メッセージが完成した場合はそのバイト列を返す。</summary>
    public byte[]? Push(byte data)
    {
        // リアルタイムメッセージは他のメッセージの途中にも割り込める
        if (data >= 0xF8) return [data];

        if (data >= 0x80)
        {
            if (data == 0xF7)
            {
                if (_buffer.Count == 0 || _buffer[0] != 0xF0) return null;
                _buffer.Add(data);
                return Complete();
            }

            _buffer.Clear();
            _buffer.Add(data);
            // システムコモンメッセージはランニングステータスを解除する
            _runningStatus = (data < 0xF0) ? data : (byte)0;
            return (GetLength(data) == 1) ? Complete() : null;
        }

        if (_buffer.Count == 0)
        {
            if (_runningStatus == 0) return null;
            _buffer.Add(_runningStatus);
        }
        _buffer.Add(data);

        if (_buffer[0] == 0xF0) return null;
        return (_buffer.Count >= GetLength(_buffer[0])) ? Complete() : null;
    }

    private byte[] Complete()
    {
        byte[] message = _buffer.ToArray();
        _buffer.Clear();
        return message;
    }

    private static int GetLength(byte status)
    {
        if (status >= 0xF0)
        {
            return status switch
            {
                0xF0 => int.MaxValue,
                0xF1 or 0xF3 => 2,
                0xF2 => 3,
                _ => 1
            };
        }
        return ((status & 0xF0) is 0xC0 or 0xD0) ? 2 : 3;
    }
}
