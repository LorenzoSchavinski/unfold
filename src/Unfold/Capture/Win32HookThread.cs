using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Unfold.Capture;

internal sealed class Win32HookThread : IDisposable
{
    private const uint WmQuit = 0x0012;
    private const uint PmNoRemove = 0x0000;
    private const int ReadyTimeoutMs = 2000;
    private const int JoinTimeoutMs = 1000;

    // Keep hook delegates rooted for the lifetime of the thread so GC cannot collect them while hooks are active.
    private readonly NativeMethods.LowLevelHookProc _mouseProc;
    private readonly NativeMethods.LowLevelHookProc _keyboardProc;
    private readonly ManualResetEventSlim _readyEvent = new ManualResetEventSlim(false);

    private Thread? _thread;
    private uint _nativeThreadId;
    private int _started;
    private int _disposed;

    public Win32HookThread(
        NativeMethods.LowLevelHookProc mouseProc,
        NativeMethods.LowLevelHookProc keyboardProc)
    {
        ArgumentNullException.ThrowIfNull(mouseProc);
        ArgumentNullException.ThrowIfNull(keyboardProc);

        _mouseProc = mouseProc;
        _keyboardProc = keyboardProc;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        var thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "Unfold.InputHooks",
            Priority = ThreadPriority.AboveNormal,
        };
        thread.SetApartmentState(ApartmentState.STA);

        _thread = thread;
        thread.Start();
        _readyEvent.Wait(ReadyTimeoutMs);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        uint threadId = Volatile.Read(ref _nativeThreadId);
        if (threadId != 0)
        {
            PostThreadMessage(threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        Thread? thread = _thread;
        _thread = null;

        bool exited = thread is null || thread.Join(JoinTimeoutMs);
        if (exited)
        {
            _readyEvent.Dispose();
        }
    }

    private void ThreadMain()
    {
        IntPtr mouseHook = IntPtr.Zero;
        IntPtr keyboardHook = IntPtr.Zero;

        try
        {
            // Force message queue creation before publishing the thread ID so PostThreadMessage(WM_QUIT) always succeeds.
            PeekMessage(out _, IntPtr.Zero, 0, 0, PmNoRemove);
            Volatile.Write(ref _nativeThreadId, GetCurrentThreadId());

            if (Volatile.Read(ref _disposed) == 0)
            {
                IntPtr moduleHandle = NativeMethods.GetModuleHandle(null);
                mouseHook = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WH_MOUSE_LL,
                    _mouseProc,
                    moduleHandle,
                    0);
                keyboardHook = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WH_KEYBOARD_LL,
                    _keyboardProc,
                    moduleHandle,
                    0);
            }

            _readyEvent.Set();

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (mouseHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(mouseHook);
            }

            if (keyboardHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(keyboardHook);
            }

            GC.KeepAlive(_mouseProc);
            GC.KeepAlive(_keyboardProc);
            _readyEvent.Set();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public NativeMethods.POINT pt;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(
        out MSG lpMsg,
        IntPtr hWnd,
        uint wMsgFilterMin,
        uint wMsgFilterMax,
        uint wRemoveMsg);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetMessage(
        out MSG lpMsg,
        IntPtr hWnd,
        uint wMsgFilterMin,
        uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(
        uint idThread,
        uint msg,
        IntPtr wParam,
        IntPtr lParam);
}
