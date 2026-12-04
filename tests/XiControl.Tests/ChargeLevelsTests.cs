using FluentAssertions;
using XiControl.Config;
using XiControl.Wmi;
using Xunit;

namespace XiControl.Tests;

/// <summary>
/// Уровни порога заряда (MIFS 0x10/0x02) — маппинг код↔% и клэмп конфига.
/// Таблица снята с железа (TM2424) и задокументирована в docs/12-charge-levels.md:
/// прошивка держит {0,1,4,5,6,7,8}, остальное отвергает.
/// </summary>
public sealed class ChargeLevelsTests
{
    [Theory]
    [InlineData(100, 0)]
    [InlineData(80, 1)]   // legacy-код (его же пишет OEM для 80%)
    [InlineData(70, 5)]
    [InlineData(60, 6)]
    [InlineData(50, 7)]
    [InlineData(40, 8)]
    public void ChargeCodeForPercent_MapsSupportedLevels(int percent, byte expected)
        => Mifs.ChargeCodeForPercent(percent).Should().Be(expected);

    [Theory]
    [InlineData(90)]   // код 3 прошивка отвергает — 90% недоступно
    [InlineData(75)]
    [InlineData(0)]
    [InlineData(-10)]
    [InlineData(120)]
    public void ChargeCodeForPercent_RejectsUnsupported(int percent)
        => Mifs.ChargeCodeForPercent(percent).Should().BeNull("прошивка держит только фиксированный набор уровней");

    [Theory]
    [InlineData((byte)0, 100)]
    [InlineData((byte)1, 80)]
    [InlineData((byte)4, 80)]   // granular-дубль legacy-единицы
    [InlineData((byte)5, 70)]
    [InlineData((byte)8, 40)]
    public void ChargePercentForCode_MapsBack(byte code, int expected)
        => Mifs.ChargePercentForCode(code).Should().Be(expected);

    [Theory]
    [InlineData((byte)2)]
    [InlineData((byte)3)]
    [InlineData((byte)9)]
    public void ChargePercentForCode_UnknownCode_IsNull(byte code)
        => Mifs.ChargePercentForCode(code).Should().BeNull();

    [Fact]
    public void Presets_AreAllWritable()
        => Mifs.ChargeCarePresets.Should().OnlyContain(p => Mifs.ChargeCodeForPercent(p) != null,
            "каждый пресет UI должен быть записываемым уровнем");

    [Fact]
    public void CarePercent_DefaultsTo80_ForFreshConfig()
        => new AppConfig().CarePercent().Should().Be(80, "дефолт = прежнее поведение (миграция старых config.json)");

    [Fact]
    public void CarePercent_ClampsHandEditedGarbage()
    {
        var cfg = new AppConfig { CareLimitPercent = 73 };   // правка руками мимо набора

        cfg.CarePercent().Should().Be(80, "неподдержанное значение гасим фолбэком, а не пишем в прошивку");
    }

    [Fact]
    public void CarePercent_KeepsSupportedValue()
        => new AppConfig { CareLimitPercent = 60 }.CarePercent().Should().Be(60);

    // ---- Цель «В дорогу» (XIC-113) ----

    [Fact]
    public void TravelPercent_DefaultsTo100_ForFreshConfig()
        => new AppConfig().TravelPercent().Should().Be(100, "дефолт = прежнее поведение");

    [Fact]
    public void TravelPercent_KeepsLevelAboveCare()
        => new AppConfig { CareLimitPercent = 60, TravelLimitPercent = 80 }.TravelPercent().Should().Be(80);

    [Theory]
    [InlineData(60, 60)]   // не выше порога — в дорогу «заряд до того же» бессмыслен
    [InlineData(80, 70)]   // порог «беречь» подняли после выбора — цель ниже порога
    [InlineData(60, 90)]   // правка руками мимо набора прошивки
    public void TravelPercent_FallsBackTo100(int care, int travel)
        => new AppConfig { CareLimitPercent = care, TravelLimitPercent = travel }.TravelPercent().Should().Be(100);

    [Theory]
    [InlineData(80, new[] { 100 })]
    [InlineData(60, new[] { 100, 80, 70 })]
    [InlineData(40, new[] { 100, 80, 70, 60, 50 })]
    public void TravelChoices_Are100AndPresetsAboveCare(int care, int[] expected)
        => AppConfig.TravelChoices(care).Should().Equal(expected);

    [Theory]
    [InlineData(false, false, 100)]
    [InlineData(true, false, 60)]
    [InlineData(true, true, 80)]
    [InlineData(false, true, 100)]   // рассинхрон «в дорогу» без защиты — держать нечего
    public void ChargeTargetPercent_FollowsCareAndTravel(bool care, bool travel, int expected)
        => new AppConfig { ChargeCare = care, TravelMode = travel, CareLimitPercent = 60, TravelLimitPercent = 80 }
            .ChargeTargetPercent().Should().Be(expected);
}
