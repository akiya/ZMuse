using System.Runtime.InteropServices;

namespace ZMuse.App.Audio;

/// <summary>
/// Windows の MIDI 出力デバイス (winmm)。
/// 長い SysEx も送信完了を待ってからバッファを解放する。
/// </summary>
internal sealed class MidiOutDevice : IDisposable
{
    private const uint HeaderDone = 0x0000_0001;
    private const int StillPlaying = 65; // MIDIERR_STILLPLAYING
    private const int SysExTimeoutMilliseconds = 3000;

    private IntPtr _handle;

    private MidiOutDevice(IntPtr handle) => _handle = handle;

    /// <summary>利用可能な MIDI 出力デバイス名の一覧（添字がデバイス番号）。</summary>
    public static IReadOnlyList<string> GetDeviceNames()
    {
        var names = new List<string>();
        int count = midiOutGetNumDevs();
        for (int i = 0; i < count; i++)
        {
            int rc = midiOutGetDevCaps((IntPtr)i, out MidiOutCaps caps, Marshal.SizeOf<MidiOutCaps>());
            names.Add((rc == 0) ? caps.Name : string.Empty);
        }
        return names;
    }

    /// <summary>名前を指定してデバイスを開く。見つからない・開けない場合は null。</summary>
    public static MidiOutDevice? TryOpen(string deviceName)
    {
        var names = GetDeviceNames();
        for (int i = 0; i < names.Count; i++)
        {
            if (names[i] != deviceName) continue;
            return (midiOutOpen(out IntPtr handle, i, IntPtr.Zero, IntPtr.Zero, 0) == 0)
                ? new MidiOutDevice(handle)
                : null;
        }
        return null;
    }

    public void Send(byte[] message)
    {
        if (_handle == IntPtr.Zero || message.Length == 0) return;

        if (message[0] == 0xF0 || message.Length > 3)
        {
            SendLong(message);
            return;
        }

        int packed = 0;
        for (int i = 0; i < message.Length; i++) packed |= message[i] << (8 * i);
        _ = midiOutShortMsg(_handle, packed);
    }

    private void SendLong(byte[] message)
    {
        IntPtr data = Marshal.AllocHGlobal(message.Length);
        IntPtr header = Marshal.AllocHGlobal(Marshal.SizeOf<MidiHeader>());
        int size = Marshal.SizeOf<MidiHeader>();
        bool release = true;
        try
        {
            Marshal.Copy(message, 0, data, message.Length);
            Marshal.StructureToPtr(new MidiHeader { Data = data, BufferLength = (uint)message.Length }, header, false);

            if (midiOutPrepareHeader(_handle, header, size) != 0) return;
            if (midiOutLongMsg(_handle, header, size) == 0)
            {
                var wait = System.Diagnostics.Stopwatch.StartNew();
                while ((Marshal.PtrToStructure<MidiHeader>(header).Flags & HeaderDone) == 0 &&
                       wait.ElapsedMilliseconds < SysExTimeoutMilliseconds)
                {
                    Thread.Sleep(1);
                }
            }

            if (midiOutUnprepareHeader(_handle, header, size) == StillPlaying)
            {
                _ = midiOutReset(_handle);
                release = (midiOutUnprepareHeader(_handle, header, size) != StillPlaying);
            }
        }
        finally
        {
            // ドライバが使用中のメモリは解放しない
            if (release)
            {
                Marshal.FreeHGlobal(header);
                Marshal.FreeHGlobal(data);
            }
        }
    }

    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;
        _ = midiOutClose(_handle);
        _handle = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MidiOutCaps
    {
        public ushort ManufacturerId;
        public ushort ProductId;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public ushort Technology;
        public ushort Voices;
        public ushort Notes;
        public ushort ChannelMask;
        public uint Support;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MidiHeader
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public IntPtr Next;
        public IntPtr Reserved;
        public uint Offset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public IntPtr[] ReservedArray;
    }

    [DllImport("winmm.dll")] private static extern int midiOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "midiOutGetDevCapsW")]
    private static extern int midiOutGetDevCaps(IntPtr deviceId, out MidiOutCaps caps, int size);
    [DllImport("winmm.dll")] private static extern int midiOutOpen(out IntPtr handle, int deviceId, IntPtr callback, IntPtr instance, int flags);
    [DllImport("winmm.dll")] private static extern int midiOutShortMsg(IntPtr handle, int message);
    [DllImport("winmm.dll")] private static extern int midiOutPrepareHeader(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] private static extern int midiOutUnprepareHeader(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] private static extern int midiOutLongMsg(IntPtr handle, IntPtr header, int size);
    [DllImport("winmm.dll")] private static extern int midiOutReset(IntPtr handle);
    [DllImport("winmm.dll")] private static extern int midiOutClose(IntPtr handle);
}
