namespace ZmsStudio.Core.Sound;

/// <summary>
/// OpmTimer の内部状態スナップショット（巻き戻しシーク用）。
/// </summary>
public readonly record struct OpmTimerState(
    int ClkA,
    int ClkB,
    bool LoadA,
    bool LoadB,
    bool EnableA,
    bool EnableB,
    byte Status,
    double RemainA,
    double RemainB,
    double PeriodA,
    double PeriodB);

/// <summary>
/// YM2151 (OPM) の Timer A / Timer B をサンプルレート基準でエミュレートするタイマー。
/// X68000 の OPM クロック（4.0MHz）を前提とし、ZMUSIC v2 の割り込み駆動に使用する。
/// </summary>
public sealed class OpmTimer
{
    private const double DefaultOpmClockHz = 4_000_000.0;

    private readonly double _clockHz;
    private readonly double _sampleRate;

    // レジスタ状態
    private int _clka;          // Timer A プリセット値（10bit: $10 上位8bit, $11 下位2bit）
    private int _clkb;          // Timer B プリセット値（8bit: $12）
    private bool _loadA;        // Timer A 動作中
    private bool _loadB;        // Timer B 動作中
    private bool _enableA;      // Timer A IRQ 有効
    private bool _enableB;      // Timer B IRQ 有効

    // オーバーフロー状態（bit0 = Timer A, bit1 = Timer B）
    private byte _status;

    // 残り時間（秒）
    private double _remainA;
    private double _remainB;

    // 現在の周期（秒）
    private double _periodA;
    private double _periodB;

    /// <summary>
    /// コンストラクタ。
    /// </summary>
    /// <param name="sampleRate">Tick() を呼び出す基準サンプルレート (Hz)</param>
    /// <param name="clockHz">OPM クロック周波数 (Hz)。X68000 は 4,000,000</param>
    public OpmTimer(double sampleRate, double clockHz = DefaultOpmClockHz)
    {
        _sampleRate = sampleRate;
        _clockHz = clockHz;
        RecalcPeriodA();
        RecalcPeriodB();
    }

    /// <summary>
    /// タイマー状態を初期化する。
    /// </summary>
    public void Reset()
    {
        _clka = 0;
        _clkb = 0;
        _loadA = false;
        _loadB = false;
        _enableA = false;
        _enableB = false;
        _status = 0;
        RecalcPeriodA();
        RecalcPeriodB();
        _remainA = _periodA;
        _remainB = _periodB;
    }

    /// <summary>
    /// 現在のタイマー状態をスナップショットとして取得する。
    /// </summary>
    public OpmTimerState CaptureState() => new(
        _clka, _clkb, _loadA, _loadB, _enableA, _enableB,
        _status, _remainA, _remainB, _periodA, _periodB);

    /// <summary>
    /// スナップショットからタイマー状態を復元する。
    /// </summary>
    public void RestoreState(OpmTimerState state)
    {
        _clka = state.ClkA;
        _clkb = state.ClkB;
        _loadA = state.LoadA;
        _loadB = state.LoadB;
        _enableA = state.EnableA;
        _enableB = state.EnableB;
        _status = state.Status;
        _remainA = state.RemainA;
        _remainB = state.RemainB;
        _periodA = state.PeriodA;
        _periodB = state.PeriodB;
    }

    /// <summary>
    /// YM2151 へのレジスタ書き込みを受け取り、タイマー関連レジスタ ($10, $11, $12, $14) を更新する。
    /// </summary>
    public void WriteReg(byte adr, byte dat)
    {
        switch (adr)
        {
            case 0x10: // CLKA1（上位 8bit）
                _clka = (_clka & 0x003) | (dat << 2);
                RecalcPeriodA();
                break;

            case 0x11: // CLKA2（下位 2bit）
                _clka = (_clka & 0x3FC) | (dat & 0x03);
                RecalcPeriodA();
                break;

            case 0x12: // CLKB（8bit）
                _clkb = dat;
                RecalcPeriodB();
                break;

            case 0x14: // タイマー制御（bit7:CSM, bit5:FRESET_B, bit4:FRESET_A, bit3:IRQEN_B, bit2:IRQEN_A, bit1:LOAD_B, bit0:LOAD_A）
                if ((dat & 0x10) != 0) _status = (byte)(_status & ~0x01);
                if ((dat & 0x20) != 0) _status = (byte)(_status & ~0x02);

                _enableA = (dat & 0x04) != 0;
                _enableB = (dat & 0x08) != 0;

                bool newLoadA = (dat & 0x01) != 0;
                bool newLoadB = (dat & 0x02) != 0;

                if (newLoadA && !_loadA)
                {
                    _remainA = _periodA;
                }
                if (newLoadB && !_loadB)
                {
                    _remainB = _periodB;
                }

                _loadA = newLoadA;
                _loadB = newLoadB;
                break;
        }
    }

    /// <summary>
    /// 1 サンプル分だけタイマーを進める。
    /// </summary>
    public void Tick()
    {
        double dt = 1.0 / _sampleRate;

        if (_loadA)
        {
            _remainA -= dt;
            if (_remainA <= 0.0)
            {
                _remainA += _periodA;
                if (_enableA)
                {
                    _status |= 0x01;
                }
            }
        }

        if (_loadB)
        {
            _remainB -= dt;
            if (_remainB <= 0.0)
            {
                _remainB += _periodB;
                if (_enableB)
                {
                    _status |= 0x02;
                }
            }
        }
    }

    /// <summary>
    /// 次のタイマーオーバーフロー（または maxTicks）まで一括で時間を進める。
    /// 高速スキップ／シーク時のループ回数を大幅に削減するために使用する。
    /// </summary>
    public long AdvanceToNextInterrupt(long maxTicks)
    {
        if (maxTicks <= 0) return 0;
        if ((_status & 0x03) != 0) return 0;

        double minRemain = double.PositiveInfinity;
        if (_loadA && _remainA < minRemain) minRemain = _remainA;
        if (_loadB && _remainB < minRemain) minRemain = _remainB;

        if (double.IsPositiveInfinity(minRemain))
        {
            return maxTicks;
        }

        long ticks = minRemain <= 0.0 ? 1 : (long)Math.Ceiling(minRemain * _sampleRate);
        if (ticks < 1) ticks = 1;
        if (ticks > maxTicks) ticks = maxTicks;

        double dt = ticks / _sampleRate;

        if (_loadA)
        {
            _remainA -= dt;
            if (_remainA <= 0.0)
            {
                while (_remainA <= 0.0) _remainA += _periodA;
                if (_enableA)
                {
                    _status |= 0x01;
                }
            }
        }

        if (_loadB)
        {
            _remainB -= dt;
            if (_remainB <= 0.0)
            {
                while (_remainB <= 0.0) _remainB += _periodB;
                if (_enableB)
                {
                    _status |= 0x02;
                }
            }
        }

        return ticks;
    }

    /// <summary>
    /// タイマーのステータスフラグ（bit0 = Timer A オーバーフロー, bit1 = Timer B オーバーフロー）を返す。
    /// </summary>
    public byte ReadStatus() => _status;

    private void RecalcPeriodA()
    {
        // YM2151 Timer A: 64 * (1024 - CLKA) / fM
        _periodA = 64.0 * (1024 - _clka) / _clockHz;
    }

    private void RecalcPeriodB()
    {
        // YM2151 Timer B: 1024 * (256 - CLKB) / fM
        _periodB = 1024.0 * (256 - _clkb) / _clockHz;
    }
}
