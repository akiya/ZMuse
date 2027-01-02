#nullable enable
namespace ZMuse.Core.ZMusic;

/// <summary>
/// シーク後に音源の状態を復元するため、送信済みメッセージから MIDI 1ch 分の状態を記録する。
/// </summary>
internal sealed class MidiChannelState
{
    private int _program = -1;
    private int _pressure = -1;
    private (byte Lsb, byte Msb)? _pitchBend;
    private readonly SortedDictionary<int, byte> _controls = new();

    // RPN / NRPN。キーは (NRPN か, 番号 MSB, 番号 LSB)
    private readonly Dictionary<(bool Nrpn, byte Msb, byte Lsb), (int Msb, int Lsb)> _parameters = new();
    private bool _nrpnSelected;

    public MidiChannelState Clone()
    {
        var copy = new MidiChannelState
        {
            _program = _program,
            _pressure = _pressure,
            _pitchBend = _pitchBend,
            _nrpnSelected = _nrpnSelected
        };
        foreach (var kv in _controls) copy._controls[kv.Key] = kv.Value;
        foreach (var kv in _parameters) copy._parameters[kv.Key] = kv.Value;
        return copy;
    }

    public void Clear()
    {
        _program = -1;
        _pressure = -1;
        _pitchBend = null;
        _nrpnSelected = false;
        _controls.Clear();
        _parameters.Clear();
    }

    public void Apply(byte[] message)
    {
        switch (message[0] & 0xF0)
        {
            case 0xB0: ApplyControl(message[1], message[2]); break;
            case 0xC0: _program = message[1]; break;
            case 0xD0: _pressure = message[1]; break;
            case 0xE0: _pitchBend = (message[1], message[2]); break;
        }
    }

    private void ApplyControl(byte number, byte value)
    {
        switch (number)
        {
            case 6:
            case 38:
                ApplyDataEntry(number == 6, value);
                break;
            case 98:
            case 99:
                _nrpnSelected = true;
                _controls[number] = value;
                break;
            case 100:
            case 101:
                _nrpnSelected = false;
                _controls[number] = value;
                break;
            case 121: // Reset All Controllers
                _pressure = -1;
                _pitchBend = null;
                foreach (int n in new[] { 1, 11, 64, 65, 66, 67, 98, 99, 100, 101 }) _controls.Remove(n);
                break;
            case 96:  // Data Increment / Decrement は記録しない
            case 97:
            case 120: // All Sound Off
            case 123: // All Notes Off
                break;
            default:
                _controls[number] = value;
                break;
        }
    }

    private void ApplyDataEntry(bool isMsb, byte value)
    {
        int msbNo = _nrpnSelected ? 99 : 101;
        int lsbNo = _nrpnSelected ? 98 : 100;
        if (!_controls.TryGetValue(msbNo, out byte msb) || !_controls.TryGetValue(lsbNo, out byte lsb)) return;
        if (msb == 127 && lsb == 127) return; // RPN NULL

        var key = (_nrpnSelected, msb, lsb);
        var current = _parameters.TryGetValue(key, out var found) ? found : (Msb: -1, Lsb: -1);
        _parameters[key] = isMsb ? (value, current.Lsb) : (current.Msb, value);
    }

    /// <summary>記録した状態を再現するメッセージ列を追加する。</summary>
    public void AppendRestoreMessages(int channel, List<byte[]> output)
    {
        byte control = (byte)(0xB0 | channel);

        // バンクセレクトはプログラムチェンジより先に送る
        foreach (int bank in new[] { 0, 32 })
        {
            if (_controls.TryGetValue(bank, out byte v)) output.Add([control, (byte)bank, v]);
        }
        if (_program >= 0) output.Add([(byte)(0xC0 | channel), (byte)_program]);

        foreach (var kv in _controls)
        {
            if (kv.Key is 0 or 32 or 98 or 99 or 100 or 101) continue;
            output.Add([control, (byte)kv.Key, kv.Value]);
        }

        foreach (var kv in _parameters)
        {
            output.Add([control, (byte)(kv.Key.Nrpn ? 99 : 101), kv.Key.Msb]);
            output.Add([control, (byte)(kv.Key.Nrpn ? 98 : 100), kv.Key.Lsb]);
            if (kv.Value.Msb >= 0) output.Add([control, 6, (byte)kv.Value.Msb]);
            if (kv.Value.Lsb >= 0) output.Add([control, 38, (byte)kv.Value.Lsb]);
        }

        // 選択中の RPN / NRPN 番号を元に戻す（後から選んだ方を最後に送る）
        int[] selectors = _nrpnSelected ? [101, 100, 99, 98] : [99, 98, 101, 100];
        foreach (int number in selectors)
        {
            if (_controls.TryGetValue(number, out byte v)) output.Add([control, (byte)number, v]);
        }

        if (_pitchBend is { } bend) output.Add([(byte)(0xE0 | channel), bend.Lsb, bend.Msb]);
        if (_pressure >= 0) output.Add([(byte)(0xD0 | channel), (byte)_pressure]);
    }
}
