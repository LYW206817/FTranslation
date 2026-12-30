using System.Runtime.InteropServices;
using System.Windows.Threading;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

/// <summary>只比较真实指针活动与钩子回调，不注入鼠标事件。静止、锁屏和拖动途中不重装。</summary>
internal sealed class MouseHookHealth
{
    private ScreenPoint? _previous;
    private long _heartbeat;
    private int _misses;

    internal bool ShouldRearm(ScreenPoint? cursor, long heartbeat, bool held)
    {
        if (cursor is null || held || _heartbeat != heartbeat) _misses = 0;
        else if (_previous is not null && cursor != _previous) _misses++;
        _heartbeat = heartbeat;
        _previous = cursor;
        if (_misses < 2) return false;
        _misses = 0;
        return true;
    }
}

public sealed partial class LowLevelMouseMonitor
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);
    private readonly MouseHookHealth _health = new();
    private Dispatcher? _pump;
    private Timer? _healthTimer;
    private volatile bool _disposed;
    private int _checking;
    private int _failures;

    internal event Action<bool>? AvailabilityChanged;

    public void Start()
    {
        Task<int> started;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_hookThread is { IsAlive: true }) return;
            _healthTimer ??= new Timer(CheckThread, null, CheckInterval, CheckInterval);
            started = StartThread();
        }
        if (!started.Wait(TimeSpan.FromSeconds(5)) || started.Result != 0)
            throw new InvalidOperationException("Mouse hook unavailable. Recovery is pending.");
    }

    private Task<int> StartThread()
    {
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _hookThread = new Thread(() => RunPump(ready)) { IsBackground = true, Name = "FT.MouseHook" };
        _hookThread.SetApartmentState(ApartmentState.STA);
        _hookThread.Start();
        return ready.Task;
    }

    private void RunPump(TaskCompletionSource<int> ready)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
                _pump = Dispatcher.CurrentDispatcher;
                Install();
                ready.TrySetResult(_hook == 0 ? -1 : 0);
            }
            // 安装失败时仍保留消息泵，下一轮检查在同一线程重试。
            Dispatcher.Run();
        }
        finally
        {
            ready.TrySetResult(-1);
            lock (_gate)
            {
                if (_hook != 0) NativeMethods.UnhookWindowsHookEx(_hook);
                _hook = 0;
                _pump = null;
                _checking = 0;
            }
        }
    }

    private void CheckThread(object? state)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_hookThread is not { IsAlive: true })
            {
                _ = StartThread();
                return;
            }
            if (_pump is not { HasShutdownStarted: false } pump || Interlocked.Exchange(ref _checking, 1) != 0) return;
            pump.BeginInvoke(DispatcherPriority.Background, CheckHook);
        }
    }

    private void CheckHook()
    {
        try
        {
            if (_disposed) return;
            ScreenPoint? cursor = NativeMethods.GetCursorPos(out var pt) ? new ScreenPoint(pt.X, pt.Y) : null;
            var held = NativeMethods.GetAsyncKeyState(1 /* VK_LBUTTON */) < 0;
            var missed = _health.ShouldRearm(cursor, _heartbeat, held);
            if (held || cursor is null || !missed && _hook != 0) return;
            lock (_gate)
            {
                if (!_disposed) Install();
            }
        }
        finally { Interlocked.Exchange(ref _checking, 0); }
    }

    private void Install()
    {
        // 钩子只在所属线程上切换。先撤旧钩，系统已静默移除时会返回 ERROR_INVALID_HOOK_HANDLE。
        if (_hook != 0 && !NativeMethods.UnhookWindowsHookEx(_hook) && Marshal.GetLastWin32Error() != 1404) return;
        _buttonDown = false;
        _clickCount = 0;
        _lastClickMs = 0;
        _proc ??= HookProc;
        _hook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _proc, NativeMethods.GetModuleHandle(null), 0);
        if (_hook == 0)
        {
            if (++_failures == 3) AvailabilityChanged?.Invoke(false);
            return;
        }
        if (_failures > 0) AvailabilityChanged?.Invoke(true);
        _failures = 0;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _healthTimer?.Dispose();
            _healthTimer = null;
            if (_pump is { HasShutdownStarted: false } pump) pump.BeginInvokeShutdown(DispatcherPriority.Send);
        }
    }
}
