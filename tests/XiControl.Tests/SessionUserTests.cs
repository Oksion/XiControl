using FluentAssertions;
using XiControl.Config;
using Xunit;

namespace XiControl.Tests;

/// <summary>
/// SessionUser — кого считать пользователем, когда elevated-процесс идёт не от имени вошедшего
/// человека (XIC-111): «Защита администратора» Windows 11 запускает его от ADMIN_&lt;имя&gt;.
/// Значения — с живой машины (TM2424, 04.12.2026).
/// </summary>
public sealed class SessionUserTests
{
    private const string ProcName = @"NOTEBOOK\ADMIN_Mi", ProcSid = "S-1-5-21-1-2-3-1005";
    private const string ProcAppData = @"C:\Users\ADMIN_Mi\AppData\Roaming";
    private const string UserName = @"NOTEBOOK\Mi", UserSid = "S-1-5-21-1-2-3-1001";
    private const string UserAppData = @"C:\Users\Mi\AppData\Roaming";

    [Fact]
    public void Pick_ЗащитаАдминистратора_БерётВладельцаСеанса()
    {
        var u = SessionUser.Pick(ProcName, ProcSid, ProcAppData, UserName, UserSid, UserAppData);

        u.Name.Should().Be(UserName);
        u.Sid.Should().Be(UserSid);
        u.AppData.Should().Be(UserAppData);
        u.Foreign.Should().BeTrue();
        u.ProcessSid.Should().Be(ProcSid, "по нему ищем мёртвую задачу старых версий");
    }

    [Fact]
    public void Pick_ОбычныйUac_ПроцессИЕстьПользователь()
    {
        var u = SessionUser.Pick(UserName, UserSid, UserAppData, UserName, UserSid, UserAppData);

        u.Name.Should().Be(UserName);
        u.Foreign.Should().BeFalse();
    }

    [Theory]
    [InlineData(null, UserSid, UserAppData)]      // WTS не ответил
    [InlineData(UserName, null, UserAppData)]     // имя не перевелось в SID
    [InlineData(UserName, UserSid, null)]         // профиль не нашли — не теряем настройки совсем
    public void Pick_НеУзналиВладельца_ОстаётсяУчёткаПроцесса(string? name, string? sid, string? appData)
    {
        var u = SessionUser.Pick(ProcName, ProcSid, ProcAppData, name, sid, appData);

        u.Name.Should().Be(ProcName);
        u.AppData.Should().Be(ProcAppData);
        u.Foreign.Should().BeFalse();
    }

    [Theory]
    [InlineData(@"%USERPROFILE%\AppData\Roaming", @"C:\Users\Mi\AppData\Roaming")]
    [InlineData(@"%userprofile%\AppData\Roaming", @"C:\Users\Mi\AppData\Roaming")]
    [InlineData(@"D:\Profiles\Mi\Roaming", @"D:\Profiles\Mi\Roaming")]            // перенаправленная папка
    [InlineData(@"%HOMESHARE%\Roaming", @"C:\Users\Mi\AppData\Roaming")]           // чужую переменную не раскрываем
    [InlineData(null, @"C:\Users\Mi\AppData\Roaming")]
    [InlineData("", @"C:\Users\Mi\AppData\Roaming")]
    public void ExpandAppData_РаскрываетПрофилемВладельца(string? shellFolder, string expected)
        => SessionUser.ExpandAppData(shellFolder, @"C:\Users\Mi").Should().Be(expected);

    [Fact]
    public void ExpandAppData_БезПрофиля_Null()
        => SessionUser.ExpandAppData(@"%USERPROFILE%\AppData\Roaming", null).Should().BeNull();

    // ── XIC-114: реестр, папки оболочки и переменные владельца сеанса ──

    private static readonly SessionUser.Info Foreign = new(UserName, UserSid, UserAppData, ProcName, ProcSid);
    private static readonly SessionUser.Info Own = new(UserName, UserSid, UserAppData, UserName, UserSid);
    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    [Fact]
    public void HivePath_ЧужаяУчётка_КустВладельцаСеанса()
        => SessionUser.HivePath(Foreign, Personalize).Should().Be($@"{UserSid}\{Personalize}");

    [Fact]
    public void HivePath_ПроцессИЕстьПользователь_ОбычныйHkcu()
        => SessionUser.HivePath(Own, Personalize).Should().BeNull();

    [Fact]
    public void UserVars_ПеременныеВладельца_АНеУчёткиПроцесса()
    {
        var vars = SessionUser.UserVars(Foreign, @"C:\Users\Mi");

        vars["USERPROFILE"].Should().Be(@"C:\Users\Mi");
        vars["APPDATA"].Should().Be(UserAppData);
        vars["LOCALAPPDATA"].Should().Be(@"C:\Users\Mi\AppData\Local");
        vars["USERNAME"].Should().Be("Mi", "без домена, как в среде");
    }

    [Fact]
    public void UserVars_ПрофильНеНашли_ПрофильныеПеременныеНеПодменяются()
    {
        var vars = SessionUser.UserVars(Foreign, null);

        vars.Should().ContainKey("APPDATA").And.NotContainKey("USERPROFILE").And.NotContainKey("LOCALAPPDATA");
    }

    [Theory]
    [InlineData(@"%USERPROFILE%\Music\ready.wav", @"C:\Users\Mi\Music\ready.wav")]   // подсказка поля «свой звук»
    [InlineData(@"%userprofile%\Music\ready.wav", @"C:\Users\Mi\Music\ready.wav")]
    [InlineData(@"""%LOCALAPPDATA%\Programs\app.exe"" --user %USERNAME%", @"""C:\Users\Mi\AppData\Local\Programs\app.exe"" --user Mi")]
    [InlineData(@"%APPDATA%\Telegram Desktop\Telegram.exe", @"C:\Users\Mi\AppData\Roaming\Telegram Desktop\Telegram.exe")]
    [InlineData(@"%ProgramFiles%\app\app.exe", @"%ProgramFiles%\app\app.exe")]         // машинное — оставляем среде процесса
    [InlineData(@"C:\Tools\app.exe", @"C:\Tools\app.exe")]
    [InlineData("100%", "100%")]
    public void Substitute_ПодставляетТолькоПеременныеВладельца(string text, string expected)
        => SessionUser.Substitute(text, SessionUser.UserVars(Foreign, @"C:\Users\Mi")).Should().Be(expected);

    [Theory]
    [InlineData(@"%USERPROFILE%\AppData\Roaming\Microsoft\Windows\Start Menu\Programs",
                @"C:\Users\Mi\AppData\Roaming\Microsoft\Windows\Start Menu\Programs")]
    [InlineData(@"%APPDATA%\Microsoft\Windows\Start Menu\Programs",
                @"C:\Users\Mi\AppData\Roaming\Microsoft\Windows\Start Menu\Programs")]
    [InlineData(@"D:\Profiles\Mi\Programs", @"D:\Profiles\Mi\Programs")]   // перенаправленная папка
    [InlineData(@"%HOMESHARE%\Programs", "стандартное")]                    // чужую переменную не раскрываем
    [InlineData(null, "стандартное")]
    [InlineData(" ", "стандартное")]
    public void ExpandShellFolder_РаскрываетПрофилемВладельца(string? raw, string expected)
        => SessionUser.ExpandShellFolder(raw, SessionUser.UserVars(Foreign, @"C:\Users\Mi"), "стандартное")
            .Should().Be(expected);

    // процесс идёт от самого пользователя — обёртки обязаны быть прозрачными
    [Fact]
    public void НаЖивойМашине_БезЧужойУчётки_ВсёКакУПроцесса()
    {
        if (SessionUser.Current.Foreign) return; // тесты запущены из-под «Защиты администратора» elevated

        SessionUser.Programs.Should().Be(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
        SessionUser.ProcessPrograms.Should().BeNull();
        SessionUser.ProfileDir.Should().Be(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        SessionUser.Expand(@"%USERPROFILE%\x").Should().Be(Environment.ExpandEnvironmentVariables(@"%USERPROFILE%\x"));
        using var key = SessionUser.OpenUserKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer");
        key.Should().NotBeNull();
    }

    // на машине разработчика и в CI процесс идёт от самого пользователя — живой вызов не должен
    // ни упасть, ни увести каталог данных в сторону
    [Fact]
    public void Current_НаЖивойМашине_ДаётСуществующийКаталог()
    {
        var u = SessionUser.Current;

        u.Name.Should().NotBeNullOrEmpty();
        Directory.Exists(u.AppData).Should().BeTrue();
    }
}
