using FluentAssertions;
using XiControl.SystemIntegration;
using XiControl.Wmi;
using Xunit;

namespace XiControl.Tests;

/// <summary>
/// Возврат выбранного режима, когда прошивка сама меняет его на смене питания (XIC-110, issue #109).
/// Сценарии — из журнала автора: RedmiBook Pro 16 2025 с зарядкой 140 Вт уходит в Auto на
/// подключении и отключении, причём событие приходит то после уведомления о питании, то до него.
/// </summary>
public sealed class ModeHoldTests
{
    private const long T0 = 1_000_000; // «сейчас», далеко от нуля, как TickCount64 работающей машины

    private static ModeHold WithChoice(PerfMode mode)
    {
        var hold = new ModeHold();
        hold.Choose(mode);
        return hold;
    }

    [Fact]
    public void Fn_K_вдали_от_смены_питания_это_выбор()
    {
        var hold = WithChoice(PerfMode.Eco);

        hold.Firmware(PerfMode.Turbo, T0).Should().Be((true, (PerfMode?)null));
        hold.Intended.Should().Be(PerfMode.Turbo);
    }

    // журнал #109, 20:42:32: подключили 140 Вт, первое чтение — Eco, затем событие 0x09 (Auto)
    [Fact]
    public void Смена_режима_сразу_после_смены_питания_это_прошивка_возвращаем_выбор()
    {
        var hold = WithChoice(PerfMode.Eco);
        hold.PowerChanged(T0);

        hold.Firmware(PerfMode.Auto, T0 + 200).Should().Be((false, (PerfMode?)PerfMode.Eco));
        hold.Intended.Should().Be(PerfMode.Eco, "событие прошивки — не выбор человека");
    }

    [Fact]
    public void Эхо_нашего_возврата_не_выбор_и_не_повод_возвращать_снова()
    {
        var hold = WithChoice(PerfMode.Eco);
        hold.PowerChanged(T0);
        hold.Firmware(PerfMode.Auto, T0 + 200);

        hold.Firmware(PerfMode.Eco, T0 + 400).Should().Be((false, (PerfMode?)null));
        hold.Intended.Should().Be(PerfMode.Eco);
    }

    // Full-speed на батарее прошивка не примет — не воюем: один возврат за переход
    [Fact]
    public void Возврат_один_на_переход()
    {
        var hold = WithChoice(PerfMode.FullSpeed);
        hold.PowerChanged(T0);
        hold.Firmware(PerfMode.Auto, T0 + 200).Restore.Should().Be(PerfMode.FullSpeed);

        hold.Firmware(PerfMode.Auto, T0 + 600).Restore.Should().BeNull();
        hold.Check(PerfMode.Auto, T0 + 3000).Should().BeNull();
        hold.Intended.Should().Be(PerfMode.FullSpeed, "намерение остаётся до следующего перехода");
    }

    [Fact]
    public void Следующий_переход_снова_разрешает_возврат()
    {
        var hold = WithChoice(PerfMode.FullSpeed);
        hold.PowerChanged(T0);
        hold.Firmware(PerfMode.Auto, T0 + 200);

        hold.PowerChanged(T0 + 60_000);
        hold.Check(PerfMode.Auto, T0 + 63_000).Should().Be(PerfMode.FullSpeed);
    }

    // журнал #109, 21:11:58: прошивка уже в Auto к первому чтению после отключения 140 Вт —
    // событие пришло раньше уведомления о питании и было принято за Fn+K
    [Fact]
    public void Событие_перед_уведомлением_о_питании_отменяется_задним_числом()
    {
        var hold = WithChoice(PerfMode.Eco);
        hold.Firmware(PerfMode.Auto, T0).Accept.Should().BeTrue("питание ещё не сменилось — похоже на Fn+K");

        hold.PowerChanged(T0 + 300).Should().BeTrue();
        hold.Intended.Should().Be(PerfMode.Eco);
        hold.Check(PerfMode.Auto, T0 + 3300).Should().Be(PerfMode.Eco);
    }

    [Fact]
    public void Fn_K_задолго_до_смены_питания_остаётся_выбором()
    {
        var hold = WithChoice(PerfMode.Eco);
        hold.Firmware(PerfMode.Turbo, T0);

        hold.PowerChanged(T0 + ModeHold.BeforeMs + 1).Should().BeFalse();
        hold.Intended.Should().Be(PerfMode.Turbo);
    }

    [Fact]
    public void Явный_выбор_смена_питания_не_отменяет()
    {
        var hold = WithChoice(PerfMode.Eco);
        hold.Firmware(PerfMode.Eco, T0);    // эхо нашей же записи
        hold.Choose(PerfMode.Quiet);        // и сразу выбор в панели

        hold.PowerChanged(T0 + 100).Should().BeFalse();
        hold.Intended.Should().Be(PerfMode.Quiet);
    }

    [Fact]
    public void Сверка_молчит_когда_всё_совпадает_или_окно_прошло()
    {
        var hold = WithChoice(PerfMode.Eco);
        hold.PowerChanged(T0);

        hold.Check(PerfMode.Eco, T0 + 3000).Should().BeNull("режим на месте");
        hold.Check(null, T0 + 3000).Should().BeNull("прошивка не ответила — судить не о чем");
        hold.Check(PerfMode.Auto, T0 + ModeHold.AfterMs + 1).Should().BeNull("окно смены питания прошло");
    }

    [Fact]
    public void Смена_режима_после_окна_снова_выбор()
    {
        var hold = WithChoice(PerfMode.Eco);
        hold.PowerChanged(T0);

        hold.Firmware(PerfMode.Turbo, T0 + ModeHold.AfterMs + 1).Accept.Should().BeTrue();
        hold.Intended.Should().Be(PerfMode.Turbo);
    }

    [Fact]
    public void Режим_профиля_питания_важнее_последнего_выбора()
    {
        var hold = WithChoice(PerfMode.Eco);
        hold.PowerChanged(T0);

        hold.Firmware(PerfMode.Auto, T0 + 200, want: PerfMode.Turbo).Restore.Should().Be(PerfMode.Turbo);
    }

    [Fact]
    public void Без_известного_выбора_ничего_не_возвращаем()
    {
        var hold = new ModeHold();
        hold.PowerChanged(T0);

        hold.Firmware(PerfMode.Auto, T0 + 200).Should().Be((false, (PerfMode?)null));
        hold.Check(PerfMode.Auto, T0 + 3000).Should().BeNull();
        hold.Intended.Should().BeNull();
    }
}
