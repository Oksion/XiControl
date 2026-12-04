using System.Diagnostics;
using System.Runtime.InteropServices;

namespace XiControl.SystemIntegration;

/// <summary>Действия для «оживления» спец-клавиш: проекция, настройки, Copilot, мультимедиа, погасить экран.</summary>
public static class KeyActions
{
    private const byte VK_LWIN = 0x5B, VK_SHIFT = 0x10, VK_P = 0x50, VK_C = 0x43,
                       VK_S = 0x53, VK_TAB = 0x09;
    // Мультимедиа и «калькулятор» — стандартные VK, их ловит шелл, а не конкретное окно
    private const byte VK_VOLUME_DOWN = 0xAE, VK_VOLUME_UP = 0xAF;
    private const byte VK_MEDIA_NEXT = 0xB0, VK_MEDIA_PREV = 0xB1, VK_MEDIA_STOP = 0xB2,
                       VK_MEDIA_PLAY_PAUSE = 0xB3, VK_LAUNCH_APP2 = 0xB7;
    private const uint KEYEVENTF_KEYUP = 0x02;

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] INPUT[] inputs, int size);

    private const uint ASFW_ANY = uint.MaxValue;

    // INPUT с мышиной частью — самый большой член union, его размер и задаёт sizeof(INPUT)
    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;     // 0 = INPUT_MOUSE
        public MOUSEINPUT Mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public IntPtr ExtraInfo;
    }

    /// <summary>
    /// Разрешить окну, которое мы сейчас запустим, выйти на передний план (XIC-90). Клавиша
    /// приходит к нам WMI-событием, а не вводом, поэтому для Windows наш трей-процесс — фоновый,
    /// и защита от кражи фокуса оставляла «Параметры»/программу позади активного окна (проверено
    /// на TM2424). Пустое событие мыши (без движения и кнопок — на экране ничего не происходит)
    /// делает нас «последним получившим ввод», а с этим правом AllowSetForegroundWindow
    /// передаёт его запускаемому процессу. Приём PowerToys Run; синтетический Alt, как у форка,
    /// не нужен — он раскрывал бы меню в активном окне.
    /// </summary>
    private static void GrantForeground()
    {
        try
        {
            _ = SendInput(1, [new INPUT { Type = 0 }], Marshal.SizeOf<INPUT>());
            _ = AllowSetForegroundWindow(ASFW_ANY);
        }
        catch (Exception ex) { Log.Ex("KeyActions.GrantForeground", ex); }
    }

    /// <summary>
    /// Проекция экрана — окно выбора режима (как Win+P). Синтетический Win+P из
    /// elevated-процесса Explorer иногда не подхватывает; нативный DisplaySwitch.exe
    /// открывает то же окно напрямую и надёжнее. Откат — эмуляция Win+P.
    /// </summary>
    public static void Projection()
    {
        try
        {
            string ds = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "DisplaySwitch.exe");
            if (File.Exists(ds)) { GrantForeground(); Process.Start(new ProcessStartInfo(ds) { UseShellExecute = false }); return; }
        }
        catch (Exception ex) { Log.Ex("KeyActions.Projection", ex); /* откатываемся на Win+P */ }
        WinCombo(VK_P);
    }

    /// <summary>
    /// Погасить экран, не усыпляя систему (XIC-88): <c>SC_MONITORPOWER = 2</c> — то же, что делает
    /// Windows по таймауту экрана. Через паузу: экран гасится на нажатии, а отпускание клавиши
    /// (и щелчок тачпада) — это ввод, который тут же разбудил бы его обратно. Посылаем, а не
    /// отправляем: синхронный <c>SendMessage</c> на HWND_BROADCAST ждёт каждое окно, и одно
    /// зависшее приложение повесило бы нас вместе с ним.
    /// </summary>
    public static void ScreenOff() => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(ScreenOffDelayMs).ConfigureAwait(false);
            if (!PostMessage(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, MonitorOff))
                Log.Write($"KeyActions.ScreenOff: PostMessage не удался, ошибка {Marshal.GetLastPInvokeError()}");
        }
        catch (Exception ex) { Log.Ex("KeyActions.ScreenOff", ex); }
    });

    /// <summary>Пауза перед гашением, мс: дольше, чем держат клавишу при обычном нажатии.</summary>
    internal const int ScreenOffDelayMs = 500;

    private static readonly IntPtr HWND_BROADCAST = 0xFFFF;
    private const uint WM_SYSCOMMAND = 0x0112;
    private static readonly IntPtr SC_MONITORPOWER = 0xF170, MonitorOff = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>Нейропомощник — открыть Windows Copilot (Win+C).</summary>
    public static void Copilot() => WinCombo(VK_C);

    /// <summary>Ножницы Windows — системный экранный фрагмент (Win+Shift+S).</summary>
    public static void Screenshot() => Combo([VK_LWIN, VK_SHIFT], VK_S);

    /// <summary>Представление задач Windows (Win+Tab).</summary>
    public static void TaskView() => WinCombo(VK_TAB);

    /// <summary>Открыть Параметры Windows (опция "SettingsKey": "settings").</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S4036",
        Justification = "ms-settings: — URI-протокол, его разрешает оболочка, а не поиск exe по PATH")]
    public static void OpenSettings()
    {
        GrantForeground();
        try { Process.Start(new ProcessStartInfo("ms-settings:") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Ex("KeyActions.OpenSettings", ex); /* URI-обработчик может отсутствовать */ }
    }

    /// <summary>
    /// Запустить команду одной строкой: путь к exe/файлу/URL + аргументы. Путь с пробелами —
    /// в кавычках; строка без кавычек, целиком являющаяся существующим файлом, — тоже путь
    /// (совместимость со старым AiKeyProgram без кавычек).
    /// </summary>
    public static void LaunchCommand(string command)
    {
        var (path, args) = ParseCommand(command, File.Exists);
        Launch(path, args);
    }

    /// <summary>
    /// Разобрать командную строку в (path, args) — чистая функция без побочных эффектов.
    /// <paramref name="fileExists"/> — сидка проверки «строка без кавычек целиком является
    /// существующим файлом» (в проде <see cref="File.Exists(string)"/>); вынесена ради тестов.
    /// args = null, если аргументов нет.
    /// </summary>
    internal static (string Path, string? Args) ParseCommand(string command, Func<string, bool> fileExists)
    {
        command = command.Trim();
        string path;
        string? args = null;
        if (command.StartsWith('"'))
        {
            int end = command.IndexOf('"', 1);
            if (end > 0) { path = command[1..end]; args = command[(end + 1)..].Trim(); }
            else path = command.Trim('"');
        }
        else
        {
            int sp = command.IndexOf(' ');
            if (sp > 0 && !fileExists(Config.SessionUser.Expand(command)))
            { path = command[..sp]; args = command[(sp + 1)..].Trim(); }
            else path = command;
        }
        return (path, string.IsNullOrWhiteSpace(args) ? null : args);
    }

    /// <summary>Запустить произвольную программу/файл/URL (действие "launch" у клавиш).
    /// http/https-ссылки — через <see cref="ShellOpen.OpenUrl"/>, без прав администратора.</summary>
    public static void Launch(string path, string? args = null)
    {
        try
        {
            // %USERPROFILE% и компания — вошедшего человека, а не учётки процесса (XIC-114)
            path = Config.SessionUser.Expand(path.Trim());
            // веб-ссылка — в браузер без нашего админского токена (аргументы у URL смысла не имеют);
            // права на передний план выдаём и здесь: клавиша — не ввод, без них окно уйдёт назад (XIC-90)
            if (ShellOpen.TryWebUrl(path, out _)) { GrantForeground(); ShellOpen.OpenUrl(path); return; }
            args = string.IsNullOrWhiteSpace(args) ? null : Config.SessionUser.Expand(args);
            string? dir = File.Exists(path) ? Path.GetDirectoryName(path) : null;
            GrantForeground();
            // Процесс идёт от чужой учётки («Защита администратора»): прямой запуск поднял бы программу
            // от ADMIN_<имя> в пустом профиле — свой мессенджер открылся бы «с нуля». Просим Explorer.
            // При обычном UAC путь прежний: программа, как и раньше, наследует наш токен.
            if (Config.SessionUser.Current.Foreign && ShellOpen.RunViaShell(path, args, dir)) return;
            var psi = new ProcessStartInfo(path) { UseShellExecute = true };
            if (args is not null) psi.Arguments = args;
            if (dir is not null) psi.WorkingDirectory = dir;
            Process.Start(psi);
        }
        catch (Exception ex) { Log.Ex("KeyActions.Launch", ex); }
    }

    /// <summary>Воспроизведение / пауза. Медиа-клавишу получает владелец медиа-сессии
    /// Windows (SMTC), поэтому работает с любым плеером — своей интеграции не нужно.</summary>
    /// <summary>Шаг громкости: положительный — громче, отрицательный — тише. Штатными
    /// клавишами, а не через IAudioEndpointVolume: так работает системный OSD громкости,
    /// и человек видит привычную шкалу вместо нашей выдумки (XIC-61).</summary>
    public static void VolumeStep(int taps)
    {
        byte key = taps > 0 ? VK_VOLUME_UP : VK_VOLUME_DOWN;
        for (int i = 0; i < Math.Min(Math.Abs(taps), 20); i++) TapKey(key);
    }

    public static void MediaPlayPause() => TapKey(VK_MEDIA_PLAY_PAUSE);

    /// <summary>Следующий трек.</summary>
    public static void MediaNext() => TapKey(VK_MEDIA_NEXT);

    /// <summary>Предыдущий трек.</summary>
    public static void MediaPrev() => TapKey(VK_MEDIA_PREV);

    /// <summary>Остановить воспроизведение.</summary>
    public static void MediaStop() => TapKey(VK_MEDIA_STOP);

    /// <summary>
    /// Калькулятор — именно клавишей, а не Process.Start: в Win11 это UWP-приложение, а мы
    /// запущены elevated, и запуск UWP из-под админа ненадёжен. VK уходит в шелл, поэтому
    /// калькулятор открывается от имени пользователя — как и должен.
    /// </summary>
    public static void Calculator() => TapKey(VK_LAUNCH_APP2);

    // Нажать и отпустить одну клавишу (медиа/запуск приложения — без модификаторов)
    private static void TapKey(byte vk)
    {
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    private static void WinCombo(byte vk)
        => Combo([VK_LWIN], vk);

    private static void Combo(ReadOnlySpan<byte> modifiers, byte vk)
    {
        foreach (byte modifier in modifiers)
            keybd_event(modifier, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        for (int i = modifiers.Length - 1; i >= 0; i--)
            keybd_event(modifiers[i], 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }
}
