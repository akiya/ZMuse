using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MDPlayer.Driver.ZMS.nise68
{
    /// <summary>
    /// 68000 仮想メモリ上のブロック管理クラス（下位・ベストフィット・上位確保および解放・リサイズ対応）。
    /// </summary>
    public class memMng
    {
        // デフォルトのメモリ領域上限（defUSP = 0x00FE_0000 と衝突しない安全領域まで）
        private const uint DefaultMaxPtr = 0x00B0_0000;
        private const uint HardMaxPtr = 0x00F8_0000;
        private const uint BlockAlign = 4;

        public Dictionary<uint, uint> dicMng = new Dictionary<uint, uint>();
        private readonly uint minPtr;
        private readonly uint maxPtr;
        public uint Address { get; internal set; } = 0x2000;
        public int allocCount
        {
            get
            {
                return dicMng.Count;
            }
            set { }
        }

        public memMng(uint startAdr)
        {
            minPtr = AlignUp(startAdr);
            // ZMUSIC 常駐などで startAdr が 0x00B0_0000 を超える場合も、スタック手前まで確保できるようにする
            uint dynamicMax = Math.Max(DefaultMaxPtr, minPtr + 0x0040_0000u);
            maxPtr = Math.Min(HardMaxPtr, dynamicMax);
            if (maxPtr < minPtr)
            {
                maxPtr = minPtr;
            }
            dicMng.Clear();
            allocCount = 0;
            Address = 0x2000;
        }

        private static uint AlignUp(uint size)
        {
            uint rem = size % BlockAlign;
            return rem == 0 ? size : size + (BlockAlign - rem);
        }

        /// <summary>
        /// プログラムロード領域など、既存アドレスの固定ブロックを登録する。
        /// </summary>
        public bool Set(uint memPtr, uint size)
        {
            if (dicMng.ContainsKey(memPtr)) return false;

            dicMng.Add(memPtr, AlignUp(size));
            return true;
        }

        /// <summary>
        /// DOS _SETBLOCK 相当：確保済みブロックのサイズを変更する。
        /// 後続の確保済みブロックや領域上限と重複する場合は false を返す。
        /// </summary>
        public bool Change(uint newptr, uint newlen)
        {
            if (!dicMng.ContainsKey(newptr)) return false;

            uint alignedLen = newlen == 0 ? BlockAlign : AlignUp(newlen);
            ulong newEnd = (ulong)newptr + alignedLen;
            if (newEnd > maxPtr) return false;

            foreach (var kv in dicMng)
            {
                if (kv.Key == newptr) continue;
                ulong otherStart = kv.Key;
                ulong otherEnd = (ulong)kv.Key + kv.Value;
                if (newptr < otherEnd && newEnd > otherStart)
                {
                    return false;
                }
            }

            dicMng[newptr] = alignedLen;
            return true;
        }

        /// <summary>
        /// 下位アドレスからメモリを確保する（DOS _MALLOC 相当）。
        /// </summary>
        public int Malloc(uint bytesize)
        {
            return Malloc2(0, bytesize);
        }

        /// <summary>
        /// 確保モードを指定してメモリを確保する（DOS _MALLOC2 相当）。
        /// mode 0: 下位ファーストフィット / mode 1: ベストフィット / mode 2: 上位ファーストフィット。
        /// </summary>
        public int Malloc2(ushort mode, uint bytesize)
        {
            uint alignedSize = bytesize == 0 ? BlockAlign : AlignUp(bytesize);
            if (maxPtr <= minPtr || alignedSize > maxPtr - minPtr)
            {
                return -1;
            }

            // [minPtr, maxPtr) 内の空き区間を列挙する
            var gaps = new List<(uint Start, uint End)>();
            var blocks = dicMng
                .Select(kv => (Start: kv.Key, End: (uint)Math.Min((ulong)kv.Key + kv.Value, uint.MaxValue)))
                .OrderBy(b => b.Start)
                .ToList();

            uint cursor = minPtr;
            foreach (var b in blocks)
            {
                if (b.End <= cursor) continue;
                if (b.Start >= maxPtr) break;
                if (b.Start > cursor)
                {
                    gaps.Add((cursor, b.Start));
                }
                if (b.End > cursor)
                {
                    cursor = AlignUp(b.End);
                }
            }
            if (cursor < maxPtr)
            {
                gaps.Add((cursor, maxPtr));
            }

            uint chosen = uint.MaxValue;
            switch (mode & 0x03)
            {
                case 0: // 下位から最初に収まる区間
                    foreach (var g in gaps)
                    {
                        if (g.End - g.Start >= alignedSize)
                        {
                            chosen = g.Start;
                            break;
                        }
                    }
                    break;

                case 1: // 最小の適合区間（ベストフィット）
                    uint bestSize = uint.MaxValue;
                    foreach (var g in gaps)
                    {
                        uint gapSize = g.End - g.Start;
                        if (gapSize >= alignedSize && gapSize < bestSize)
                        {
                            bestSize = gapSize;
                            chosen = g.Start;
                        }
                    }
                    break;

                case 2: // 上位から最初に収まる区間（ZPCNV.R の一時ワーク確保で使用）
                    for (int i = gaps.Count - 1; i >= 0; i--)
                    {
                        var g = gaps[i];
                        if (g.End - g.Start >= alignedSize)
                        {
                            chosen = (g.End - alignedSize) & ~(BlockAlign - 1);
                            break;
                        }
                    }
                    break;

                default:
                    return -1;
            }

            if (chosen == uint.MaxValue) return -1;

            dicMng.Add(chosen, alignedSize);
            return (int)chosen;
        }

        /// <summary>
        /// 確保済みブロックを解放する（DOS _MFREE 相当）。
        /// </summary>
        public int Mfree(uint ptr)
        {
            if (!dicMng.Remove(ptr))
                return -1;
            return 0;
        }
    }
}
