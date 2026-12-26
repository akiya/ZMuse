using System;
using System.Collections.Generic;
using System.Text;

namespace MDPlayer.Driver.ZMS.nise68
{
    public class Memory68
    {
        public byte[] mem = null;
        public List<memhook> hookList;
        public Action<uint, byte> OnAnyByteWrite;
        private memhook cachedHook = null;
        private uint cachedAdr = uint.MaxValue;
        private uint addressMask;

        // ダーティページ追跡（4KB 単位。スナップショット復元・高速巻き戻し用）
        public const int PageSize = 4096;
        private const int PageShift = 12;
        private bool _trackDirtyPages = false;
        private bool[] _dirtyFlags = null;
        private byte[][] _basePages = null;

        public void EnableDirtyPageTracking()
        {
            int pageCount = (int)(mem.Length / PageSize);
            _dirtyFlags = new bool[pageCount];
            _basePages = new byte[pageCount][];
            _trackDirtyPages = true;
        }

        public void DisableDirtyPageTracking()
        {
            _trackDirtyPages = false;
            _dirtyFlags = null;
            _basePages = null;
        }

        private void MarkDirtyByte(uint adr)
        {
            int page = (int)(adr >> PageShift);
            if (_dirtyFlags[page]) return;
            _dirtyFlags[page] = true;
            var backup = new byte[PageSize];
            Buffer.BlockCopy(mem, page << PageShift, backup, 0, PageSize);
            _basePages[page] = backup;
        }

        public Dictionary<int, byte[]> CaptureDirtyPages()
        {
            var result = new Dictionary<int, byte[]>();
            if (!_trackDirtyPages || _dirtyFlags == null) return result;
            for (int p = 0; p < _dirtyFlags.Length; p++)
            {
                if (!_dirtyFlags[p]) continue;
                var copy = new byte[PageSize];
                Buffer.BlockCopy(mem, p << PageShift, copy, 0, PageSize);
                result[p] = copy;
            }
            return result;
        }

        public void RestoreDirtyPages(Dictionary<int, byte[]> snapshotPages)
        {
            if (!_trackDirtyPages || _dirtyFlags == null || _basePages == null) return;

            // まず現在までに汚れた全ページをベース状態へ巻き戻す
            for (int p = 0; p < _dirtyFlags.Length; p++)
            {
                if (_dirtyFlags[p] && _basePages[p] != null)
                {
                    Buffer.BlockCopy(_basePages[p], 0, mem, p << PageShift, PageSize);
                }
            }

            // スナップショット時点で汚れていたページを上書き復元する
            foreach (var kv in snapshotPages)
            {
                int p = kv.Key;
                Buffer.BlockCopy(kv.Value, 0, mem, p << PageShift, PageSize);
            }
        }

        public Memory68(uint size = 16 * 1024 * 1024)
        {
            mem = new byte[size];
            hookList = new List<memhook>();
            addressMask = size - 1;  // 2^24 - 1 = 0xFFFFFF
        }

                 public void PokeB(uint ptr, byte dat)
                 {
        #if DEBUG
                     //if (ptr >= 0x00033D0F && ptr<= 0x00033D0F)
                     //{
                     //    ;
                     //}
        #endif
                     uint adr = ptr & addressMask;
                     if (CheckAndWriteHookAddressByte(adr, dat)) return;
                     if (_trackDirtyPages) MarkDirtyByte(adr);
                     mem[adr] = dat;
                     OnAnyByteWrite?.Invoke(adr, dat);
                 }

                 public void PokeW(uint ptr, UInt16 dat)//BE
                 {
        #if DEBUG
                     //if (ptr >= 0x00033D0F && ptr <= 0x00033D0F + 2)
                     //{
                     //    ;
                     //}
        #endif
                     uint a0 = ptr & addressMask;
                     uint a1 = (ptr + 1) & addressMask;
                     if (_trackDirtyPages)
                     {
                         MarkDirtyByte(a0);
                         if ((a0 >> PageShift) != (a1 >> PageShift)) MarkDirtyByte(a1);
                     }
                     mem[a0] = (byte)(dat >> 8);
                     mem[a1] = (byte)dat;
                 }

                 public void PokeL(uint ptr, UInt32 dat)//BE
                 {
        #if DEBUG
                     //if (ptr >= 0x00033D0F && ptr <= 0x00033D0F + 4)
                     //{
                     //    ;
                     //}
        #endif
                     uint a0 = ptr & addressMask;
                     uint a1 = (ptr + 1) & addressMask;
                     uint a2 = (ptr + 2) & addressMask;
                     uint a3 = (ptr + 3) & addressMask;
                     if (_trackDirtyPages)
                     {
                         MarkDirtyByte(a0);
                         if ((a0 >> PageShift) != (a3 >> PageShift)) MarkDirtyByte(a3);
                     }
                     mem[a0] = (byte)(dat >> 24);
                     mem[a1] = (byte)(dat >> 16);
                     mem[a2] = (byte)(dat >> 8);
                     mem[a3] = (byte)dat;
                 }

        public byte PeekB(uint ptr)
        {
            uint adr = ptr & addressMask;
            if (CheckAndReadHookAddressByte(adr, out byte m))
            {
                return m;
            }
            return mem[adr];
        }

        public UInt16 PeekW(uint ptr)//BE
        {
            uint adr1 = ptr & addressMask;
            uint adr2 = (ptr + 1) & addressMask;
            if (CheckAndReadHookAddressWord(adr1, out ushort m))
            {
                return m;
            }
            return (UInt16)(
                (mem[adr1] << 8)
                + (mem[adr2]));
        }

        public UInt32 PeekL(uint ptr)//BE
        {
            uint adr1 = ptr & addressMask;
            uint adr2 = (ptr + 1) & addressMask;
            uint adr3 = (ptr + 2) & addressMask;
            uint adr4 = (ptr + 3) & addressMask;
            if (CheckAndReadHookAddressLong(adr1, out uint m))
            {
                return m;
            }
            return (UInt32)(
                (mem[adr1] << 24)
                + (mem[adr2] << 16)
                + (mem[adr3] << 8)
                + (mem[adr4])
                );
        }

        public void SetHookAddress(uint startAdr, uint endAdr, Func<uint, byte, bool> write, Func<uint,uint> read)
        {
            hookList.Add(new memhook(startAdr, endAdr, read, write));
            // ソート化（startAdr でソート）
            hookList.Sort((a, b) => a.startAdr.CompareTo(b.startAdr));
        }

        private bool CheckAndReadHookAddressByte(uint adr, out byte retVal)
        {
            // キャッシュ確認
            if (cachedAdr == adr && cachedHook != null && cachedHook.startAdr <= adr && cachedHook.endAdr >= adr)
            {
                if (cachedHook.read != null)
                {
                    retVal = cachedHook.ReadB(adr);
                    return true;
                }
            }

            foreach (var hook in hookList)
            {
                if (hook.startAdr <= adr && hook.endAdr >= adr)
                {
                    if (hook.read == null) continue;
                    cachedHook = hook;
                    cachedAdr = adr;
                    retVal = hook.ReadB(adr);
                    return true;
                }
            }

            retVal = 0;
            return false;
        }

        private bool CheckAndReadHookAddressWord(uint adr, out ushort retVal)
        {
            // キャッシュ確認
            if (cachedAdr == adr && cachedHook != null && cachedHook.startAdr <= adr && cachedHook.endAdr >= adr)
            {
                if (cachedHook.read != null)
                {
                    retVal = cachedHook.ReadW(adr);
                    return true;
                }
            }

            foreach (var hook in hookList)
            {
                if (hook.startAdr <= adr && hook.endAdr >= adr)
                {
                    if (hook.read == null) continue;
                    cachedHook = hook;
                    cachedAdr = adr;
                    retVal = hook.ReadW(adr);
                    return true;
                }
            }

            retVal = 0;
            return false;
        }

        private bool CheckAndReadHookAddressLong(uint adr, out uint retVal)
        {
            // キャッシュ確認
            if (cachedAdr == adr && cachedHook != null && cachedHook.startAdr <= adr && cachedHook.endAdr >= adr)
            {
                if (cachedHook.read != null)
                {
                    retVal = cachedHook.ReadL(adr);
                    return true;
                }
            }

            foreach (var hook in hookList)
            {
                if (hook.startAdr <= adr && hook.endAdr >= adr)
                {
                    if (hook.read == null) continue;
                    cachedHook = hook;
                    cachedAdr = adr;
                    retVal = hook.ReadL(adr);
                    return true;
                }
            }

            retVal = 0;
            return false;
        }

                 private bool CheckAndWriteHookAddressByte(uint adr, byte val)
                 {
                     foreach (var hook in hookList)
                     {
                         if (hook.startAdr <= adr && hook.endAdr >= adr)
                         {
                             if (hook.write == null) continue;
                             return hook.write(adr, val);
                         }
                     }

                     return false;
                 }
            }
        }
