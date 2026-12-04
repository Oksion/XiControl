using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace XiControl.Config;

/// <summary>
/// Чей это сеанс на самом деле (XIC-111, issue #108). Приложение всегда elevated, а elevated-процесс
/// не обязан работать от имени вошедшего человека: при «Защите администратора» Windows 11 он идёт
/// от системной учётки <c>ADMIN_&lt;имя&gt;</c> с отдельным профилем, при повышении через пароль
/// чужого администратора — от того администратора. «Текущий пользователь» процесса тогда не тот,
/// кто сидит за ноутбуком: настройки начинались с нуля в чужом профиле, а задача автозапуска
/// вешалась на учётку, которая никогда не входит в систему.
///
/// Здесь — владелец сеанса (WTS) и его каталог данных. <see cref="Log"/> звать нельзя: он сам
/// спрашивает каталог данных у <see cref="AppPaths"/> — была бы рекурсия. Что выбрали, докладывает
/// Program после старта через <see cref="Note"/>.
/// </summary>
public static class SessionUser
{
    /// <param name="Name">DOMAIN\User владельца сеанса.</param>
    /// <param name="Sid">SID владельца сеанса.</param>
    /// <param name="AppData">Его %APPDATA%.</param>
    /// <param name="ProcessName">От чьего имени идёт процесс.</param>
    /// <param name="ProcessSid">SID учётки процесса.</param>
    public readonly record struct Info(string Name, string Sid, string AppData, string ProcessName, string ProcessSid)
    {
        /// <summary>Процесс идёт не от имени владельца сеанса.</summary>
        public bool Foreign => !Sid.Equals(ProcessSid, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Lazy<Info> Resolved = new(ResolveCurrent, LazyThreadSafetyMode.ExecutionAndPublication);

    public static Info Current => Resolved.Value;

    /// <summary>Строка для журнала, если процесс идёт от чужой учётки; иначе null.</summary>
    public static string? Note => Current is { Foreign: true } u
        ? $"процесс от {u.ProcessName}, сеанс {u.Name} — настройки и автозапуск ведём для {u.Name}"
        : null;

    /// <summary>
    /// Чистый выбор: кого считать пользователем. Владелец сеанса неизвестен, совпал с процессом
    /// или его профиль не нашли — остаёмся на учётке процесса (прежнее поведение): лучше настройки
    /// в «не том» профиле, чем не запуститься.
    /// </summary>
    /// <param name="processName">DOMAIN\User процесса.</param>
    /// <param name="processSid">SID процесса.</param>
    /// <param name="processAppData">%APPDATA% процесса.</param>
    /// <param name="sessionName">DOMAIN\User владельца сеанса; null — не узнали.</param>
    /// <param name="sessionSid">Его SID; null — не узнали.</param>
    /// <param name="sessionAppData">Его %APPDATA%; null — не нашли.</param>
    internal static Info Pick(string processName, string processSid, string processAppData,
        string? sessionName, string? sessionSid, string? sessionAppData)
    {
        var own = new Info(processName, processSid, processAppData, processName, processSid);
        if (string.IsNullOrEmpty(sessionName) || string.IsNullOrEmpty(sessionSid)) return own;
        if (sessionSid.Equals(processSid, StringComparison.OrdinalIgnoreCase)) return own;
        if (string.IsNullOrEmpty(sessionAppData)) return own;
        return new Info(sessionName, sessionSid, sessionAppData, processName, processSid);
    }

    /// <summary>
    /// %APPDATA% чужого профиля из его «User Shell Folders». Значение там хранится нераскрытым
    /// (<c>%USERPROFILE%\AppData\Roaming</c>): раскрывать средой процесса нельзя — подставился бы
    /// наш профиль. Незнакомая переменная или пустое значение → стандартное место в профиле.
    /// </summary>
    internal static string? ExpandAppData(string? shellFolder, string? profileDir)
    {
        if (string.IsNullOrWhiteSpace(profileDir)) return null;
        string fallback = Path.Combine(profileDir, "AppData", "Roaming");
        if (string.IsNullOrWhiteSpace(shellFolder)) return fallback;
        string s = shellFolder.Replace("%USERPROFILE%", profileDir, StringComparison.OrdinalIgnoreCase);
        return s.Contains('%') ? fallback : s;
    }

    private static Info ResolveCurrent()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string procName = Environment.UserName, procSid = "unknown";
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            procName = id.Name;
            procSid = id.User?.Value ?? procSid;

            string? user = Query(WtsUserName), domain = Query(WtsDomainName);
            if (string.IsNullOrEmpty(user)) return Pick(procName, procSid, appData, null, null, null);
            string name = string.IsNullOrEmpty(domain) ? user : $@"{domain}\{user}";
            string sid = ((SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier))).Value;
            if (sid.Equals(procSid, StringComparison.OrdinalIgnoreCase))
                return Pick(procName, procSid, appData, name, sid, appData);

            return Pick(procName, procSid, appData, name, sid, AppDataOf(sid));
        }
        catch { return Pick(procName, procSid, appData, null, null, null); } // любая неожиданность — как раньше
    }

    private static string? AppDataOf(string sid)
    {
        string? profile = Registry.GetValue(
            $@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}",
            "ProfileImagePath", null) as string;
        if (profile is not null) profile = Environment.ExpandEnvironmentVariables(profile); // там бывает %SystemDrive%
        string? shell = null;
        // куст вошедшего пользователя загружен, пока идёт его сеанс
        using (var key = Registry.Users.OpenSubKey(
                   $@"{sid}\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders"))
            shell = key?.GetValue("AppData", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        string? dir = ExpandAppData(shell, profile);
        return dir is not null && Directory.Exists(dir) ? dir : null;
    }

    private const int WtsCurrentSession = -1;
    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;

    private static string? Query(int infoClass)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, WtsCurrentSession, infoClass, out IntPtr buf, out _))
            return null;
        try { return Marshal.PtrToStringUni(buf); }
        finally { WTSFreeMemory(buf); }
    }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass,
        out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(IntPtr memory);
}
