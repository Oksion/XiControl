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
