#nullable enable
using System.Buffers.Binary;
using System.Text;

namespace ZMuse.Core.ZMusic;

/// <summary>
/// ZMUSIC v2 の ZMD トラック情報。
/// </summary>
/// <param name="TrackIndex">テーブル上のトラック番号（0-based）</param>
/// <param name="RawChannelWord">ZMD テーブル上のチャンネルワード（bit15=$8000 は PCM8 ポリ、25..32 は PCM8 独立 1..8）</param>
/// <param name="DataOffset">ZMD ファイル先頭からのトラックデータ開始オフセット</param>
/// <param name="DataLength">トラックデータの推定バイト長（次トラック先頭またはファイル終端まで）</param>
/// <param name="ChannelLabel">表示用のチャンネル名（例: FM1, PCM8-1, ADPCM）</param>
public sealed record ZmdTrackInfo(
    int TrackIndex,
    ushort RawChannelWord,
    int DataOffset,
    int DataLength,
    string ChannelLabel);

/// <summary>
/// ZMUSIC v2 形式の ZMD ファイルを解析した結果。
/// </summary>
public sealed class ZmdInfo
{
    /// <summary>ZMD フォーマットのバージョンバイト（先頭から 7 バイト目）。</summary>
    public byte Version { get; init; }

    /// <summary>共通コマンド部の先頭オフセット（通常 8）。</summary>
    public int CommonDataOffset { get; init; }

    /// <summary>トラックテーブルのトラック数フィールドのオフセット。</summary>
    public int TrackTableOffset { get; init; }

    /// <summary>.COMMENT コマンドで取得できたコメント（存在しない場合は空文字列）。</summary>
    public string Comment { get; init; } = string.Empty;

    /// <summary>各トラックの情報一覧。</summary>
    public IReadOnlyList<ZmdTrackInfo> Tracks { get; init; } = Array.Empty<ZmdTrackInfo>();

    /// <summary>
    /// 指定された ZMD オフセットが属するトラックインデックスを返す（該当しない場合は -1）。
    /// </summary>
    public int FindTrackIndexByOffset(int zmdOffset)
    {
        foreach (var trk in Tracks)
        {
            if (zmdOffset >= trk.DataOffset && zmdOffset < trk.DataOffset + trk.DataLength)
            {
                return trk.TrackIndex;
            }
        }
        return -1;
    }
}

/// <summary>
/// ZMUSIC v2 の ZMD バイナリヘッダおよびトラックテーブルを解析するパーサ。
/// ZMSC.HAS の comn_cmd / play_cnv_data に準拠。
/// </summary>
public static class ZmdParser
{
    private static readonly Encoding Sjis = Encoding.GetEncoding(932);

    /// <summary>
    /// ZMD v2 バイナリを解析する。
    /// </summary>
    public static ZmdInfo ParseV2(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10)
        {
            throw new InvalidDataException("ZMD データが短すぎます。");
        }

        // 先頭 7 バイト: $10, "ZmuSiC"
        if (data[0] != 0x10 ||
            data[1] != (byte)'Z' ||
            data[2] != (byte)'m' ||
            data[3] != (byte)'u' ||
            data[4] != (byte)'S' ||
            data[5] != (byte)'i' ||
            data[6] != (byte)'C')
        {
            throw new InvalidDataException("ZMUSIC v2 の ZMD ヘッダが見つかりません。");
        }

        byte version = data[7];
        int pos = 8;
        string comment = string.Empty;

        // ZMSC.HAS do_comn_cmd:
        // 共通コマンドが 1 つもない場合は $FF, $FF の 2 バイトを飛ばす。
        if ((sbyte)data[pos] < 0)
        {
            pos += 2;
        }
        else
        {
            pos = SkipCommonCommands(data, pos, out comment);
            // .even 境界調整（ZMD 先頭 8 バイト目からの相対でも偶数・奇数は一致）
            if ((pos & 1) != 0)
            {
                pos++;
            }
        }

        if (pos + 2 > data.Length)
        {
            throw new InvalidDataException("ZMD のトラック数フィールドが範囲外です。");
        }

        int trackTableOffset = pos;
        ushort trackCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
        pos += 2;

        var rawTracks = new List<(int Index, ushort ChWord, int DataOffset)>(trackCount);
        for (int i = 0; i < trackCount; i++)
        {
            if (pos + 6 > data.Length)
            {
                throw new InvalidDataException($"ZMD のトラックテーブル (Track {i}) が範囲外です。");
            }

            // ZMSC.HAS: move.l (a2)+, d2; lea (a2, d2.l), a4; move.w (a2)+, d2
            int relOffset = BinaryPrimitives.ReadInt32BigEndian(data.Slice(pos, 4));
            pos += 4;
            int dataOffset = pos + relOffset;
            ushort chWord = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;

            rawTracks.Add((i, chWord, dataOffset));
        }

        // 各トラックのバイト長を次のトラック開始位置またはファイル終端から算出
        var sortedOffsets = rawTracks.Select(t => t.DataOffset).OrderBy(o => o).ToArray();
        var tracks = new List<ZmdTrackInfo>(trackCount);
        foreach (var rt in rawTracks)
        {
            int endOffset = data.Length;
            foreach (int cand in sortedOffsets)
            {
                if (cand > rt.DataOffset)
                {
                    endOffset = cand;
                    break;
                }
            }
            int length = Math.Max(0, endOffset - rt.DataOffset);
            tracks.Add(new ZmdTrackInfo(rt.Index, rt.ChWord, rt.DataOffset, length, FormatChannelLabel(rt.ChWord)));
        }

        return new ZmdInfo
        {
            Version = version,
            CommonDataOffset = 8,
            TrackTableOffset = trackTableOffset,
            Comment = comment,
            Tracks = tracks
        };
    }

    private static int SkipCommonCommands(ReadOnlySpan<byte> data, int pos, out string firstComment)
    {
        firstComment = string.Empty;

        while (pos < data.Length)
        {
            byte cmd = data[pos++];
            if ((sbyte)cmd < 0)
            {
                // $FF などの終端コード
                break;
            }

            switch (cmd)
            {
                case 0x04: // m_vset: 音色番号(1) + 音色データ(55)
                case 0x1B: // m_vset2: 音色番号(1) + 音色データ(55)
                    pos += 56;
                    break;

                case 0x05: // tempo(2)
                    pos += 2;
                    break;

                case 0x15: // set_ch_mode(1)
                    pos += 1;
                    break;

                case 0x18: // midi_trns: len(2) + data(len)
                {
                    ushort len = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
                    pos += 2 + len;
                    break;
                }

                case 0x40: // adpcm_read: note(2) + pitch/vol(4) + mix(4) + trunc(4) + rev(1) + fade(4) + (filename\0 or 0+3bytes)
                {
                    pos += 19;
                    if (pos >= data.Length) break;
                    if (data[pos] == 0)
                    {
                        pos += 4;
                    }
                    else
                    {
                        pos = SkipNullTerminated(data, pos, out _);
                    }
                    break;
                }

                case 0x42: // set_mclk: mclk(1) + tmp_base(4)
                    pos += 5;
                    break;

                case 0x4A: // wave_form: size(2) + wave_n/loop(4) + words(size*2)
                {
                    ushort count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
                    pos += 2 + 4 + count * 2;
                    break;
                }

                case 0x60: // .ADPCM_LIST filename\0
                case 0x61: // print message\0
                case 0x62: // .MIDI_DUMP filename\0
                case 0x63: // .ADPCM_BLOCK_DATA filename\0
                    pos = SkipNullTerminated(data, pos, out _);
                    break;

                case 0x7E: // ダミーコード
                    break;

                case 0x7F: // .COMMENT string\0
                {
                    pos = SkipNullTerminated(data, pos, out string cmt);
                    if (string.IsNullOrEmpty(firstComment))
                    {
                        firstComment = cmt;
                    }
                    break;
                }

                default:
                    throw new InvalidDataException($"未知の ZMD 共通コマンドです: 0x{cmd:X2} (offset={pos - 1})");
            }
        }

        return pos;
    }

    private static int SkipNullTerminated(ReadOnlySpan<byte> data, int pos, out string text)
    {
        int start = pos;
        while (pos < data.Length && data[pos] != 0)
        {
            pos++;
        }
        text = Sjis.GetString(data.Slice(start, pos - start));
        if (pos < data.Length) pos++; // '\0' を読み飛ばす
        return pos;
    }

    private static string FormatChannelLabel(ushort chWord)
    {
        byte ch = (byte)(chWord & 0xFF);
        if (ch <= 7) return $"FM{ch + 1}";
        if (ch == 8) return (chWord & 0x8000) != 0 ? "PCM8-1" : "ADPCM";
        if (ch >= 25 && ch <= 32) return $"PCM8-{ch - 23}";
        return $"MIDI{ch - 8}";
    }
}
