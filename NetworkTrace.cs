using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

// Real-time ETW only. No trace file, packet contents, addresses or hostnames are recorded.
internal sealed class NetworkTrace : IDisposable
{
    private static readonly Guid Provider = new Guid("7dd42a49-5329-4832-8dfd-43d979153a88");
    private const uint RealTime = 0x100;
    private const uint EventRecordMode = 0x10000000;
    private const uint TraceControlStop = 1;
    private const uint AlreadyExists = 183;
    private const ulong InvalidTrace = ulong.MaxValue;

    // These native ETW layouts are for the x64 build. The two embedded records in
    // EVENT_TRACE_LOGFILEW are populated by OpenTrace and not consumed directly.
    [StructLayout(LayoutKind.Sequential)]
    private struct SessionProperties
    {
        public uint Length, ProviderId;
        public ulong Context;
        public long Time;
        public Guid Id;
        public uint Clock, Flags;
        public uint BufferKB, MinimumBuffers, MaximumBuffers, FileMB, Mode, FlushSeconds;
        public uint KernelFlags, AgeLimit, BufferCount, FreeBuffers, EventsLost;
        public uint Written, FileLost, RealTimeLost;
        public IntPtr ThreadId;
        public uint FileOffset, NameOffset;
    }
    [StructLayout(LayoutKind.Sequential, Size = 88)]
    private struct NativeEvent { private long alignment; }
    [StructLayout(LayoutKind.Sequential, Size = 280)]
    private struct NativeHeader { private long alignment; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TraceLog
    {
        public IntPtr FileName, LoggerName;
        public long CurrentTime;
        public uint Read, Mode;
        public NativeEvent CurrentEvent;
        public NativeHeader Header;
        public IntPtr BufferCallback;
        public uint BufferSize, Filled, EventsLost;
        public IntPtr Callback;
        public uint IsKernel;
        public IntPtr Context;
    }
    [StructLayout(LayoutKind.Explicit, Size = 112)]
    private struct Record
    {
        [FieldOffset(16)] public long Timestamp;
        [FieldOffset(24)] public Guid Source;
        [FieldOffset(40)] public ushort EventId;
        [FieldOffset(42)] public byte Version;
        [FieldOffset(86)] public ushort Length;
        [FieldOffset(96)] public IntPtr Data;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void RecordCallback(ref Record record);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong session, string name, IntPtr properties);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong session, string name, IntPtr properties, uint control);
    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(ulong session, ref Guid guid, uint enable, byte level,
                                              ulong any, ulong all, uint timeout, IntPtr options);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern ulong OpenTraceW(ref TraceLog log);
    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace([In] ulong[] handles, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong handle);

    internal delegate void Transfer(int processId, bool download, uint bytes, bool loopback,
                                    int sourcePort, int destinationPort, long fileTime);
    private readonly Transfer receive;
    private readonly RecordCallback callback;
    private readonly string sessionName;
    private readonly object gate = new object();
    private readonly ManualResetEvent stopping = new ManualResetEvent(false);
    private Thread worker;
    private ulong consumer = InvalidTrace;
    private ulong producer;
    private IntPtr settings;
    private volatile string error = "正在连接";
    public string Error { get { return error; } }

    public NetworkTrace(string name, Transfer collect)
    {
        sessionName = name;
        receive = collect;
        callback = OnEvent;
    }

    public void Start()
    {
        worker = new Thread(Run) { IsBackground = true, Name = "Network events" };
        worker.Start();
    }

    private static int Port(IntPtr data, int offset)
    {
        return (Marshal.ReadByte(data, offset) << 8) | Marshal.ReadByte(data, offset + 1);
    }

    private static bool LocalAddress(IntPtr data, int offset, bool ipv6)
    {
        if (!ipv6) return Marshal.ReadByte(data, offset) == 127;
        if (Marshal.ReadInt64(data, offset) != 0) return false;
        int prefix = Marshal.ReadInt32(data, offset + 8);
        return (prefix == 0 && Marshal.ReadInt32(data, offset + 12) == 0x01000000)
            || (prefix == unchecked((int)0xffff0000) && Marshal.ReadByte(data, offset + 12) == 127);
    }

    private void OnEvent(ref Record record)
    {
        if (record.Source != Provider || record.Version != 0) return;
        int id = record.EventId;
        // Only TCP/UDP Send and Recv, for both address families. Retransmits are separate events.
        if (id != 10 && id != 11 && id != 26 && id != 27 &&
            id != 42 && id != 43 && id != 58 && id != 59) return;
        bool ipv6 = (id & 16) != 0;
        int portOffset = ipv6 ? 40 : 16;
        if (record.Length < portOffset + 4 || record.Data == IntPtr.Zero) return;
        IntPtr data = record.Data;
        int process = Marshal.ReadInt32(data);
        uint size = unchecked((uint)Marshal.ReadInt32(data, 4));
        if (size == 0 || process <= 0) return;
        bool local = LocalAddress(data, 8, ipv6) || LocalAddress(data, ipv6 ? 24 : 12, ipv6);
        try
        {
            receive(process, (id & 1) != 0, size, local, Port(data, portOffset + 2),
                    Port(data, portOffset), record.Timestamp);
        }
        catch (Exception) { error = "部分流量未计入"; }
    }

    private IntPtr AllocateSettings()
    {
        int length = Marshal.SizeOf(typeof(SessionProperties));
        SessionProperties properties = new SessionProperties {
            Length = (uint)(length + 4096), Id = Guid.NewGuid(), Clock = 1, Flags = 0x00020000,
            BufferKB = 32, MinimumBuffers = 4, MaximumBuffers = 64, Mode = RealTime,
            FlushSeconds = 1, NameOffset = (uint)length
        };
        IntPtr buffer = Marshal.AllocHGlobal((int)properties.Length);
        Marshal.Copy(new byte[properties.Length], 0, buffer, (int)properties.Length);
        Marshal.StructureToPtr(properties, buffer, false);
        return buffer;
    }

    private void Open()
    {
        settings = AllocateSettings();
        ulong handle;
        uint result = StartTraceW(out handle, sessionName, settings);
        if (result == AlreadyExists)
        {
            // The single-instance lock is held. Recover this app's own session after a crash.
            ControlTraceW(0, sessionName, settings, TraceControlStop);
            Marshal.FreeHGlobal(settings);
            settings = AllocateSettings();
            result = StartTraceW(out handle, sessionName, settings);
        }
        if (result != 0) throw new Win32Exception((int)result);
        producer = handle;
        Guid provider = Provider;
        result = EnableTraceEx2(producer, ref provider, 1, 4, 0x30, 0, 0, IntPtr.Zero);
        if (result != 0) throw new Win32Exception((int)result);
        TraceLog log = new TraceLog {
            LoggerName = Marshal.StringToHGlobalUni(sessionName),
            Mode = RealTime | EventRecordMode,
            Callback = Marshal.GetFunctionPointerForDelegate(callback)
        };
        try
        {
            consumer = OpenTraceW(ref log);
            if (consumer == InvalidTrace) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(log.LoggerName); }
    }

    private void Close()
    {
        if (consumer != InvalidTrace) { CloseTrace(consumer); consumer = InvalidTrace; }
        if (producer != 0) { ControlTraceW(producer, null, settings, TraceControlStop); producer = 0; }
        if (settings != IntPtr.Zero) { Marshal.FreeHGlobal(settings); settings = IntPtr.Zero; }
    }

    private void Run()
    {
        while (!stopping.WaitOne(0))
        {
            try
            {
                ulong handle;
                lock (gate)
                {
                    if (stopping.WaitOne(0)) return;
                    Open();
                    handle = consumer;
                }
                error = null;
                uint result = ProcessTrace(new[] { handle }, 1, IntPtr.Zero, IntPtr.Zero);
                if (!stopping.WaitOne(0)) error = "正在重连 (" + result + ")";
            }
            catch (Win32Exception ex)
            {
                error = ex.NativeErrorCode == 5 ? "需要管理员权限" : "采集失败 " + ex.NativeErrorCode;
            }
            catch (Exception ex) { error = ex.GetType().Name; }
            finally { lock (gate) Close(); }
            if (stopping.WaitOne(5000)) break;
        }
    }

    public void Dispose()
    {
        stopping.Set();
        lock (gate)
        {
            // Stop the source first so ProcessTrace can drain the final event buffer.
            if (producer != 0 && ControlTraceW(producer, null, settings, TraceControlStop) == 0)
                producer = 0;
        }
        if (worker != null && !worker.Join(2500))
        {
            lock (gate) Close();
            worker.Join(1000);
        }
    }
}
