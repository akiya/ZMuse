using System.Runtime.InteropServices;
using NAudio.Wave;
using ZMuse.Core.ZMusic;

namespace ZMuse.App.Audio;

/// <summary>
/// エンジンが生成した MIDI メッセージを、音声の再生位置に合わせて専用スレッドから送信する。
/// 音声はバッファ分先行して生成されるため、生成時点では送信しない。
/// </summary>
internal sealed class MidiOutputScheduler : IDisposable
{
    private readonly ZmsV2Engine _engine;
    private readonly MidiOutDevice _device;
    private Thread? _thread;
    private volatile bool _stopRequested;

    public MidiOutputScheduler(ZmsV2Engine engine, MidiOutDevice device)
    {
        _engine = engine;
        _device = device;
    }

    /// <summary>演奏開始前の初期化メッセージを送信する。</summary>
    public void SendPending() => Send(_engine.DequeueMidi(0));

    public void Start(WaveOutEvent waveOut)
    {
        int blockAlign = waveOut.OutputWaveFormat.BlockAlign;
        _thread = new Thread(() => Run(waveOut, blockAlign))
        {
            IsBackground = true,
            Name = "MIDI Output",
            Priority = ThreadPriority.AboveNormal
        };
        _thread.Start();
    }

    private void Run(WaveOutEvent waveOut, int blockAlign)
    {
        _ = timeBeginPeriod(1);
        try
        {
            while (!_stopRequested)
            {
                Send(_engine.DequeueMidi(waveOut.GetPosition() / blockAlign));
                Thread.Sleep(1);
            }
        }
        catch (NAudio.MmException)
        {
            // 音声デバイスが失われた場合は送信を終了する
        }
        finally
        {
            _ = timeEndPeriod(1);
        }
    }

    private void Send(List<byte[]> messages)
    {
        foreach (byte[] message in messages) _device.Send(message);
    }

    /// <summary>スレッドを止め、全チャンネルを消音してデバイスを閉じる。</summary>
    public void Dispose()
    {
        _stopRequested = true;
        _thread?.Join();
        _thread = null;
        Send(_engine.DrainMidiForStop());
        _device.Dispose();
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint milliseconds);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint milliseconds);
}
