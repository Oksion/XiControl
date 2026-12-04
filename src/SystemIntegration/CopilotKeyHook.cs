using System.Runtime.InteropServices;
using XiControl.Input;

namespace XiControl.SystemIntegration;

/// <summary>
/// Хост <see cref="CopilotChord"/> (XIC-89): глобальный хук клавиатуры на своём потоке. Ставится,
/// только пока на клавишу Copilot назначено действие — по умолчанию хука нет вовсе, и клавиша
/// работает как задумала Windows.
///
/// Поток свой, а не UI: низкоуровневый хук задерживает ВЕСЬ ввод клавиатуры на время колбэка, и
/// зависни UI-поток — Windows молча сняла бы хук. Колбэк короткий: решение по F23 и, на новом
/// нажатии, пустая клавиша да сигнал <see cref="Pressed"/> — само действие исполняет подписчик.
///
/// «Пуск»: Win отпускается после аккорда, и если между его нажатием и отпусканием система не
/// увидела ни одной клавиши (F23 мы проглотили, Shift не в счёт), она откроет меню «Пуск». Поэтому
/// пока Win ещё зажат, шлём нажатие-отпускание неназначенного кода 0xE8 — так же гасит «Пуск»
/// AutoHotkey. Наш синтез помечен <see cref="Marker"/>, но хук его и так пропускает: решения
/// принимаются только по F23.
/// </summary>
public sealed class CopilotKeyHook : IDisposable
{
    private static readonly IntPtr Marker = new(0x58694350); // «XiCP»

    private readonly CopilotChord _chord = new();
    private readonly object _life = new();
    private Thread? _thread;
    private uint _threadId;
    private HookProc? _proc; // делегат в поле — иначе GC соберёт его и колбэк упадёт

    /// <summary>Клавиша Copilot нажата. Приходит с потока хука — в UI-поток маршалит подписчик.</summary>
    public event Action? Pressed;

    /// <summary>Хук стоит.</summary>
    public bool Running { get { lock (_life) return _thread is not null; } }

    /// <summary>Поставить или снять хук под настройку: есть действие — нужен хук.</summary>
    public void Sync(string? action)
    {
        if (string.IsNullOrEmpty(action) || action == "none") Stop();
        else Start();
    }

    public void Start()
    {
        lock (_life)
        {
            if (_thread is not null) return;
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "XiControl.CopilotKey" };
            _thread.Start();
            ready.Wait(2000);
        }
    }

    public void Stop()
    {
        lock (_life)
        {
            if (_thread is null) return;
            PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            if (!_thread.Join(2000)) Log.Write("CopilotKey: поток хука не завершился вовремя");
            _thread = null;
        }
    }

    private void Run(ManualResetEventSlim ready)
    {
        _threadId = GetCurrentThreadId();
        _ = PeekMessage(out _, IntPtr.Zero, 0, 0, PM_NOREMOVE); // очередь потока — до сигнала «готов»
        _proc = OnHook;
        IntPtr hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        ready.Set();
        if (hook == IntPtr.Zero)
        {
            Log.Write($"CopilotKey: SetWindowsHookEx(WH_KEYBOARD_LL) не удалась, ошибка {Marshal.GetLastPInvokeError()}");
            return;
        }
        Log.Write("CopilotKey: перехват клавиши Copilot включён");
        try
        {
            while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
        }
        finally
        {
            UnhookWindowsHookEx(hook);
            _chord.Reset();
            Log.Write("CopilotKey: перехват выключен");
        }
    }

    private IntPtr OnHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0) return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        try
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (k.vkCode == CopilotChord.VkF23 && k.dwExtraInfo != Marker)
            {
                long msg = (long)wParam;
                bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
                // асинхронное состояние уже учло Win и Shift: они пришли раньше F23
                bool win = Held(VK_LWIN) || Held(VK_RWIN);
                bool shift = Held(VK_SHIFT);
                switch (_chord.F23(down, win, shift))
                {
                    case CopilotChord.Verdict.Fire:
                        MaskStart();
                        Log.Write("CopilotKey: нажата");
                        Pressed?.Invoke();
                        return 1;
                    case CopilotChord.Verdict.Swallow:
                        return 1;
                }
            }
        }
        catch (Exception ex) { Log.Ex("CopilotKey.Hook", ex); }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static bool Held(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    // Пустое нажатие, пока Win зажат: после него отпускание Win не откроет «Пуск»
    private static void MaskStart()
    {
        INPUT[] inputs =
        [
            new() { Type = INPUT_KEYBOARD, Ki = new KEYBDINPUT { Vk = VK_MASK, ExtraInfo = Marker } },
            new() { Type = INPUT_KEYBOARD, Ki = new KEYBDINPUT { Vk = VK_MASK, Flags = KEYEVENTF_KEYUP, ExtraInfo = Marker } },
        ];
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) != inputs.Length)
            Log.Write($"CopilotKey: SendInput не прошёл, ошибка {Marshal.GetLastPInvokeError()}");
    }

    public void Dispose() => Stop();

    private const int WH_KEYBOARD_LL = 13;
    private const uint WM_QUIT = 0x0012, PM_NOREMOVE = 0;
    private const long WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
    private const int VK_SHIFT = 0x10, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
    private const ushort VK_MASK = 0xE8; // неназначенный код: ни одно приложение на него не отзовётся
    private const uint INPUT_KEYBOARD = 1, KEYEVENTF_KEYUP = 0x0002;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public int vkCode, scanCode; public uint flags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public UIntPtr wParam; public IntPtr lParam; public uint time; public int ptX, ptY; }

    // INPUT — union, размер задаёт самый большой член (MOUSEINPUT): 40 байт на x64 (сборка только x64)
    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct INPUT { public uint Type; public KEYBDINPUT Ki; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort Vk, Scan; public uint Flags, Time; public IntPtr ExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, [In] INPUT[] inputs, int size);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
}
