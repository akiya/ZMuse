#nullable enable
namespace ZMuse.Core.ZMusic;

/// <summary>
/// MIDI 出力（CZ-6BM1 第1ボード）。
/// メッセージは出力フレーム位置を付けてキューに積み、再生側が音声の再生位置に合わせて取り出す。
/// </summary>
public sealed partial class ZmsV2Engine
{
    private readonly record struct TimedMidiMessage(long Frame, byte[] Data);

    private sealed record MidiSnapshot(MidiMessageAssembler.State Assembler, MidiChannelState[] Channels);

    private readonly object _midiSync = new();
    private readonly Queue<TimedMidiMessage> _midiQueue = new();
    private readonly MidiMessageAssembler _midiAssembler = new();
    private readonly MidiChannelState[] _midiChannels =
        Enumerable.Range(0, 16).Select(_ => new MidiChannelState()).ToArray();

    // RenderSamples で出力したフレーム数。シークや速度変更の影響を受けない
    private long _outputFrames;

    /// <summary>MIDI メッセージをキューに積むかどうか。取り出す側がいる場合のみ true にする。</summary>
    public bool MidiOutputEnabled { get; set; }

    /// <summary>指定した出力フレーム位置までのメッセージを取り出す。</summary>
    public List<byte[]> DequeueMidi(long upToFrame)
    {
        var result = new List<byte[]>();
        lock (_midiSync)
        {
            while (_midiQueue.TryPeek(out var message) && message.Frame <= upToFrame)
            {
                result.Add(_midiQueue.Dequeue().Data);
            }
        }
        return result;
    }

    /// <summary>未送信のノートオンを破棄し、残りのメッセージと全チャンネルの消音を返す。停止時に使用する。</summary>
    public List<byte[]> DrainMidiForStop()
    {
        lock (_midiSync)
        {
            var result = _midiQueue.Select(m => m.Data).Where(d => !IsNoteOn(d)).ToList();
            _midiQueue.Clear();
            AppendSilenceMessages(result);
            return result;
        }
    }

    private int MidiCallBack(int board, byte data)
    {
        // ZMUSIC は第1ボードのみを使用する
        if (board != 0) return 0;

        byte[]? message = _midiAssembler.Push(data);
        if (message == null) return 0;

        TrackMidiState(message);

        // 高速スキップ／シーク中は状態の記録のみ行う（SysEx は音源設定のため送る）
        if (!_suppressSoundOutput || message[0] == 0xF0) EnqueueMidi(message);
        return 0;
    }

    private void TrackMidiState(byte[] message)
    {
        if (message[0] < 0xF0)
        {
            _midiChannels[message[0] & 0x0F].Apply(message);
        }
        else if (message[0] == 0xFF || IsResetSysEx(message))
        {
            foreach (var channel in _midiChannels) channel.Clear();
        }
    }

    private void EnqueueMidi(byte[] message)
    {
        if (!MidiOutputEnabled) return;
        lock (_midiSync)
        {
            _midiQueue.Enqueue(new TimedMidiMessage(_outputFrames, message));
        }
    }

    private void ResetMidi()
    {
        lock (_midiSync)
        {
            _midiQueue.Clear();
        }
        _midiAssembler.Reset();
        foreach (var channel in _midiChannels) channel.Clear();
        _outputFrames = 0;
    }

    /// <summary>シーク開始時：未送信のノートオンを破棄して消音する。</summary>
    private void SilenceMidiForSeek()
    {
        var silence = new List<byte[]>();
        AppendSilenceMessages(silence);
        lock (_midiSync)
        {
            var remain = _midiQueue.Where(m => !IsNoteOn(m.Data)).ToArray();
            _midiQueue.Clear();
            foreach (var m in remain) _midiQueue.Enqueue(m with { Frame = _outputFrames });
        }
        silence.ForEach(EnqueueMidi);
    }

    /// <summary>シーク終了時：記録した状態を音源へ再送する。</summary>
    private void SyncMidiFromState()
    {
        var messages = new List<byte[]>();
        for (int ch = 0; ch < 16; ch++)
        {
            messages.Add([(byte)(0xB0 | ch), 121, 0]);
            _midiChannels[ch].AppendRestoreMessages(ch, messages);
        }
        messages.ForEach(EnqueueMidi);
    }

    private MidiSnapshot CaptureMidi() =>
        new(_midiAssembler.Capture(), _midiChannels.Select(c => c.Clone()).ToArray());

    private void RestoreMidi(MidiSnapshot snapshot)
    {
        _midiAssembler.Restore(snapshot.Assembler);
        for (int ch = 0; ch < 16; ch++) _midiChannels[ch] = snapshot.Channels[ch].Clone();
    }

    private static void AppendSilenceMessages(List<byte[]> output)
    {
        for (int ch = 0; ch < 16; ch++)
        {
            byte control = (byte)(0xB0 | ch);
            output.Add([control, 64, 0]);  // ダンパーペダル OFF
            output.Add([control, 123, 0]); // All Notes Off
            output.Add([control, 120, 0]); // All Sound Off
        }
    }

    private static bool IsNoteOn(byte[] message) =>
        (message[0] & 0xF0) == 0x90 && message.Length >= 3 && message[2] != 0;

    // GM System On / Roland GS Reset / Yamaha XG System On
    private static bool IsResetSysEx(byte[] m) =>
        (m is [0xF0, 0x7E, _, 0x09, _, 0xF7]) ||
        (m is [0xF0, 0x41, _, 0x42, 0x12, 0x40, 0x00, 0x7F, 0x00, _, 0xF7]) ||
        (m is [0xF0, 0x43, _, 0x4C, 0x00, 0x00, 0x7E, 0x00, 0xF7]);
}
