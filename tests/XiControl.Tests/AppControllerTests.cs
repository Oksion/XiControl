using FluentAssertions;
using XiControl.Config;
using XiControl.Localization;
using XiControl.SystemIntegration;
using XiControl.Ui;
using XiControl.Wmi;
using Xunit;

namespace XiControl.Tests;

/// <summary>
/// AppController — командный слой на фейках (план 2.1). Покрыта чистая логика:
/// заряд/«в дорогу»/режимы/стратегии старта/профили. Ветки, дёргающие реестр,
/// schtasks, яркость и живой ChangeDisplaySettings, юнитами не покрываем (план 3.3).
/// </summary>
public sealed class AppControllerTests
{
    private readonly FakeMifsClient _mifs = new();
    private readonly FakePowerEvents _power = new();
    private readonly AppConfig _cfg = new();
    private readonly List<string> _events = [];
    private readonly AlsWatcher _als = new();
    private readonly AppController _c;

    public AppControllerTests()
    {
        Log.Enabled = false;
        // лимит и авто-яркость — на фейках: без WMI и реальных таймеров (тестируются отдельно);
        // AlsWatcher без Start безопасен — COM трогается только при запуске
        var cap = new BrightnessCapGuard(_cfg, _power,
            new FakeTimer(), new FakeTimer(), () => null, (_, _, _) => Task.CompletedTask, _ => false);
        var auto = new AutoBrightnessGuard(_cfg, _power,
            new FakeTimer(), new FakeTimer(), () => null, (_, _, _) => Task.CompletedTask, _ => false, (l, _) => l);
        _c = new AppController(_mifs, _cfg, _power, new Localizer(),
            new ChargeGuard(_mifs, _power, () => _cfg.ChargeCare ? _cfg.CarePercent() : 100, new FakeTimer()),
            new RefreshRateGuard(_cfg, _power, new FakeDisplayEvents(), new FakeTimer()),
            new PowerProfileGuard(_mifs, _cfg, _power, cap, auto, new FakeTimer()), cap, auto, _als,
            new TravelChargeMonitor(_cfg, _power, new FakeTimer()),
            new TouchpadControl(_cfg), new TouchscreenControl(_cfg),
            new TouchpadDeadZone(_cfg, new TouchpadControl(_cfg)),
            // краевые ползунки: действия подменены пустышками — реальные крутили бы
            // яркость и громкость машины прямо во время прогона тестов
            new TouchpadEdgeSliders(_cfg, new TouchpadControl(_cfg), _ => { }, _ => { }))
        {
            CareChanged = on => _events.Add($"care:{on}"),
            TravelChanged = on => _events.Add($"travel:{on}"),
            TravelCancelled = () => _events.Add("travel-cancelled"),
            ModeSet = m => _events.Add($"set:{m}"),
            ModeCycled = m => _events.Add($"cycle:{m}"),
            ProfileModeApplied = () => _events.Add("profile-applied"),
            ModesReloaded = () => _events.Add("modes-reloaded"),
        };
    }

    // ---- Авто-яркость: спрос на датчик (XIC-84) ----

    [Fact]
    public void SetAutoBrightness_DrivesSensorDemand()
    {
        _c.SetAutoBrightness(true);
        _als.Demand.Should().BeTrue("включили авто-яркость — датчик нужен");

        _c.SetAutoBrightness(false);
        _als.Demand.Should().BeFalse("выключили — сенсорный стек больше не будим");
    }

    [Fact]
    public void WatchLux_HoldsSensorWhileAutoBrightnessOff()
    {
        var lease = _c.WatchLux();
        _als.Demand.Should().BeTrue("индикатор люксов на экране");

        lease.Dispose();
        _als.Demand.Should().BeFalse();
    }

    // ---- Заряд / «в дорогу» ----

    [Fact]
    public void ToggleCare_WritesFirmwareAndConfig_AndNotifies()
    {
        _c.ToggleCare(true);

        _mifs.ChargeLimitCalls.Should().Equal(80);
        _cfg.ChargeCare.Should().BeTrue();
        _events.Should().Equal("care:True");
    }

    [Fact]
    public void ToggleCare_CancelsActiveTravel()
    {
        _cfg.TravelMode = true;

        _c.ToggleCare(false);

        _cfg.TravelMode.Should().BeFalse("ручная смена лимита отменяет «в дорогу»");
    }

    [Fact]
    public void SetTravel_RequiresChargeCare()
    {
        _cfg.ChargeCare = false;

        _c.SetTravel(true);

        _cfg.TravelMode.Should().BeFalse();
        _events.Should().BeEmpty();
    }

    [Fact]
    public void SetTravel_On_DropsFirmwareProtection()
    {
        _cfg.ChargeCare = true;

        _c.SetTravel(true);

        _mifs.ChargeLimitCalls.Should().Equal(100); // снять защиту — заряд до 100%
        _cfg.TravelMode.Should().BeTrue();
        _events.Should().Equal("travel:True");
    }

    [Fact]
    public void SetTravel_Off_RestoresBaseCare()
    {
        _cfg.ChargeCare = true;
        _cfg.TravelMode = true;

        _c.SetTravel(false);

        _mifs.ChargeLimitCalls.Should().Equal(80); // вернуть «беречь 80%»
        _events.Should().Equal("travel:False");
    }

    [Fact]
    public void SetCareLimit_WhenCareActive_AppliesToFirmware()
    {
        _cfg.ChargeCare = true;

        _c.SetCareLimit(60);

        _mifs.ChargeLimitCalls.Should().Equal(60);
        _cfg.CareLimitPercent.Should().Be(60);
        _events.Should().Equal("care:True");
    }

    [Fact]
    public void SetCareLimit_WhenCareOff_OnlyRemembers()
    {
        _cfg.ChargeCare = false;

        _c.SetCareLimit(50);

        _mifs.ChargeLimitCalls.Should().BeEmpty("защита выключена — железо не трогаем, порог ждёт включения");
        _cfg.CareLimitPercent.Should().Be(50);
    }

    [Fact]
    public void SetCareLimit_DuringTravel_OnlyRemembers()
    {
        _cfg.ChargeCare = true;
        _cfg.TravelMode = true;   // «в дорогу» временно держит 100% — не перебиваем его

        _c.SetCareLimit(40);

        _mifs.ChargeLimitCalls.Should().BeEmpty();
        _cfg.CareLimitPercent.Should().Be(40);
    }

    [Fact]
    public void SetCareLimit_UnsupportedPercent_IsIgnored()
    {
        _c.SetCareLimit(90);   // прошивка такого уровня не держит (docs/12)

        _mifs.ChargeLimitCalls.Should().BeEmpty("неизвестный уровень не пишем вслепую");
        _cfg.CareLimitPercent.Should().Be(80, "выбор не изменился");
    }

    [Fact]
    public void SetCareLimit_FirmwareRejects_KeepsPreviousChoice()
    {
        bool failed = false;
        _c.FirmwareFailed = () => failed = true;
        _cfg.ChargeCare = true;
        _mifs.SetChargeLimitResult = false;   // модель без granular — прошивка отвергла уровень

        _c.SetCareLimit(40);

        _cfg.CareLimitPercent.Should().Be(80, "откатываем выбор — на железе он не применился");
        failed.Should().BeTrue();
    }

    // ---- «Аппаратного лимита нет» — только по ответу прошивки (XIC-100) ----

    [Fact]
    public void Отвергнутый_уровень_не_значит_что_лимита_нет()
    {
        _cfg.ChargeCare = true;
        _mifs.SetChargeLimitResult = false;   // прошивка не держит 40%
        _mifs.ChargeLimitSupported = true;    // а группа заряда есть

        _c.SetCareLimit(40);

        _cfg.ChargeLimitUnsupported.Should().BeFalse("другие уровни работают — программный порог тут не нужен");
    }

    [Fact]
    public void Команды_порога_нет_учимся_что_лимита_нет_а_успех_снимает()
    {
        bool failed = false;
        _c.FirmwareFailed = () => failed = true;
        _mifs.SetChargeLimitResult = false;
        _mifs.ChargeLimitSupported = false;   // 0xE0 / диалект без группы — как на TM2113

        _c.ToggleCare(true);

        _cfg.ChargeLimitUnsupported.Should().BeTrue();
        failed.Should().BeTrue();

        _mifs.SetChargeLimitResult = true;
        _c.ToggleCare(true);

        _cfg.ChargeLimitUnsupported.Should().BeFalse("прошивка приняла порог — лимит есть");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Исключение_WMI_ничему_не_учит(bool before)
    {
        bool failed = false;
        _c.FirmwareFailed = () => failed = true;
        _cfg.ChargeLimitUnsupported = before;
        _mifs.ThrowOnSetChargeLimit = true;
        _mifs.ChargeLimitSupported = !before;  // даже если чтение сказало бы обратное — его не спрашиваем

        _c.ToggleCare(true);

        _cfg.ChargeLimitUnsupported.Should().Be(before, "разовый сбой провайдера — не свойство модели");
        failed.Should().BeTrue();
    }

    [Fact]
    public void Не_смогли_спросить_мнение_не_меняем()
    {
        _mifs.SetChargeLimitResult = false;
        _mifs.ThrowOnChargeLimitSupported = true;

        _c.ToggleCare(true);
        _cfg.ChargeLimitUnsupported.Should().BeFalse();

        _mifs.ThrowOnChargeLimitSupported = false;
        _mifs.ChargeLimitSupported = null;    // ответ непонятен
        _c.ToggleCare(true);
        _cfg.ChargeLimitUnsupported.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false)]    // прошивка говорит «есть» — ложный флаг снимаем
    [InlineData(false, true)]    // «нет» — на старте не трогаем (и не ставим, и не снимаем)
    [InlineData(null, true)]     // не смогли спросить — тоже
    public void Старт_снимает_ложно_выученный_флаг(bool? supported, bool after)
    {
        _cfg.ChargeLimitUnsupported = true;
        _mifs.ChargeLimitSupported = supported;

        _c.HealChargeSupport();

        _cfg.ChargeLimitUnsupported.Should().Be(after);
    }

    [Fact]
    public void Старт_флаг_не_ставит()
    {
        _mifs.ChargeLimitSupported = false;

        _c.HealChargeSupport();

        _cfg.ChargeLimitUnsupported.Should().BeFalse("«лимита нет» — только по явному действию человека");
    }

    // ---- Примирение порога с прошивкой (XIC-17) ----

    [Fact]
    public void SyncCare_AdoptsExternalLimit_Silently()
    {
        _cfg.ChargeCare = true;
        _mifs.ChargeLimit = 50;   // порог сменили снаружи (Xiaomi PC Manager)

        _c.SyncCareFromFirmware().Should().BeTrue();

        _cfg.CareLimitPercent.Should().Be(50, "источник истины — прошивка (docs/12)");
        _cfg.ChargeCare.Should().BeTrue();
        _events.Should().BeEmpty("подхват чужого значения — не действие пользователя: OSD не показываем");
    }

    [Fact]
    public void SyncCare_Reads100_DoesNotDisarm()
    {
        // EC читается как 100 и когда защиту выключили снаружи, и — транзиентно — после сна/смены
        // питания, пока ChargeGuard не переармил (дебаунс). Принять 100 = сбросить ChargeCare и
        // разоружить гард навсегда: панель, открытая сразу после resume, молча убивала бы защиту.
        _cfg.ChargeCare = true;
        _mifs.ChargeLimit = 100;

        _c.SyncCareFromFirmware().Should().BeFalse();

        _cfg.ChargeCare.Should().BeTrue("«100» неотличим от транзиента до ре-арма — не принимаем");
        _cfg.CareLimitPercent.Should().Be(80);
    }

    [Fact]
    public void SyncCare_ExternalArming_IsAdopted()
    {
        _cfg.ChargeCare = false;
        _mifs.ChargeLimit = 60;   // защиту включили снаружи: EC сам уровень не породит — это чей-то SET

        _c.SyncCareFromFirmware().Should().BeTrue();

        _cfg.ChargeCare.Should().BeTrue();
        _cfg.CareLimitPercent.Should().Be(60);
    }

    [Fact]
    public void SyncCare_FirmwareSilent_KeepsConfig()
    {
        _cfg.ChargeCare = true;
        _mifs.ChargeLimit = null;   // прошивка не ответила

        _c.SyncCareFromFirmware().Should().BeFalse();

        _cfg.ChargeCare.Should().BeTrue("лучше показать своё значение, чем затереть его нулём");
        _cfg.CareLimitPercent.Should().Be(80);
    }

    [Fact]
    public void SyncCare_DuringTravel_DoesNothing()
    {
        _cfg.ChargeCare = true;
        _cfg.TravelMode = true;
        _mifs.ChargeLimit = 100;   // «в дорогу» и держит 100% — это наше состояние, не внешнее

        _c.SyncCareFromFirmware().Should().BeFalse();

        _cfg.ChargeCare.Should().BeTrue("иначе примирение сломало бы «в дорогу»");
        _cfg.TravelMode.Should().BeTrue();
    }

    [Fact]
    public void SyncCare_UnknownPercent_KeepsChoice()
    {
        _cfg.ChargeCare = true;
        _mifs.ChargeLimit = 90;   // такого уровня в наборе нет (docs/12)

        _c.SyncCareFromFirmware().Should().BeFalse();

        _cfg.CareLimitPercent.Should().Be(80, "неизвестный уровень в конфиг не принимаем");
    }

    [Fact]
    public void SyncCare_AlreadyInSync_ReportsNoChange()
    {
        _cfg.ChargeCare = true;
        _mifs.ChargeLimit = 80;   // ровно то, что в конфиге

        _c.SyncCareFromFirmware().Should().BeFalse("без отличий не пишем конфиг на каждое открытие панели");
    }

    [Fact]
    public void DisableTravel_IsSilentReset()
    {
        _cfg.TravelMode = true;

        _c.DisableTravel();

        _cfg.TravelMode.Should().BeFalse();
        _mifs.ChargeLimitCalls.Should().BeEmpty("защиту вернёт ChargeGuard по событию питания");
        _events.Should().Equal("travel-cancelled");
    }

    // ---- Режимы ----

    [Fact]
    public void SetMode_AppliesRemembersAndNotifies()
    {
        _cfg.RestoreMode = true;

        _c.SetMode(PerfMode.Turbo);

        _mifs.PerfModeCalls.Should().Equal(PerfMode.Turbo);
        _cfg.StartPerfMode.Should().Be(PerfMode.Turbo);
        _events.Should().Equal("set:Turbo");
    }

    [Fact]
    public void CycleMode_AdvancesByPowerOrder()
    {
        // порядок: Eco, Quiet, Balance, Auto, Turbo, FullSpeed — дефолтом не скрыт ни один:
        // набор режимов решает прошивка, а не мы (см. AppConfigMigrationTests)
        _mifs.Mode = PerfMode.Quiet;

        _c.CycleMode();

        _mifs.PerfModeCalls.Should().Equal(PerfMode.Balance);
        _events.Should().Equal("cycle:Balance");
    }

    [Fact]
    public void CycleMode_WrapsAround()
    {
        _mifs.Mode = PerfMode.FullSpeed;

        _c.CycleMode();

        _mifs.PerfModeCalls.Should().Equal(PerfMode.Eco);
    }

    [Fact]
    public void CycleMode_SkipsHiddenModes()
    {
        _c.SetModeVisible(PerfMode.Eco, false);
        _c.SetModeVisible(PerfMode.FullSpeed, false); // остаются Quiet, Balance, Auto, Turbo
        _events.Clear();
        _mifs.Mode = PerfMode.Turbo;

        _c.CycleMode();

        _mifs.PerfModeCalls.Should().Equal(PerfMode.Quiet); // wrap мимо скрытых
    }

    [Fact]
    public void CycleMode_UnknownCurrent_TreatedAsAuto()
    {
        _mifs.Mode = null; // прошивка не ответила

        _c.CycleMode();

        _mifs.PerfModeCalls.Should().Equal(PerfMode.Turbo); // после Auto
    }

    // ---- Автоопределение набора режимов по отказам прошивки (XIC-44) ----

    // Главное: отвергнутый режим не должен останавливать кольцо. Одного отказа мало, чтобы
    // режим спрятался (нужны оба источника питания), и без перехода к следующему кандидату
    // Mi-кнопка стояла бы до смены питания.
    [Fact]
    public void CycleMode_ОтвергнутыйРежимНеОстанавливаетЦикл()
    {
        _mifs.Rejects.Add(PerfMode.Balance);
        _mifs.Mode = PerfMode.Quiet;   // следующий по кольцу — как раз Balance

        _c.CycleMode();

        _mifs.PerfModeCalls.Should().Equal(PerfMode.Balance, PerfMode.Auto);
        _events.Should().Equal("cycle:Auto");
    }

    [Fact]
    public void CycleMode_ЕслиОтвергнутоВсё_ЧестнаяОшибка()
    {
        foreach (var m in AppController.AllModes) _mifs.Rejects.Add(m);
        _mifs.Mode = PerfMode.Quiet;
        bool failed = false;
        _c.FirmwareFailed = () => failed = true;

        _c.CycleMode();

        failed.Should().BeTrue();
    }

    [Fact]
    public void Отказ_ЗапоминаетсяПоИсточникуПитания()
    {
        _mifs.Rejects.Add(PerfMode.Balance);
        _mifs.Mode = PerfMode.Quiet;
        _power.IsOnline = true;

        _c.SetMode(PerfMode.Balance);

        _cfg.RejectedModes![ModeLearning.Ac].Should().Equal(PerfMode.Balance);
        _cfg.RejectedModes.Should().NotContainKey(ModeLearning.Battery);
        _c.VisibleModes.Should().Contain(PerfMode.Balance,
            "одного источника мало: от сети режим мог и работать");
    }

    // Ровно то, ради чего всё затевалось: режим, отвергнутый и от сети, и от батареи,
    // уходит из видимых сам — без свипа и без анкеты на модель.
    [Fact]
    public void Отказ_НаОбоихИсточниках_ПрячетРежим()
    {
        _mifs.Rejects.Add(PerfMode.Balance);
        _mifs.Mode = PerfMode.Quiet;

        _power.IsOnline = true;
        _c.SetMode(PerfMode.Balance);
        _power.IsOnline = false;
        _c.SetMode(PerfMode.Balance);

        // прячем у ОБОИХ источников: режима на этой машине нет вовсе (XIC-65)
        _c.HiddenModesFor(online: true).Should().Contain(PerfMode.Balance);
        _c.HiddenModesFor(online: false).Should().Contain(PerfMode.Balance);
        _c.VisibleModes.Should().NotContain(PerfMode.Balance);
    }

    // Отказ отказу рознь: молчащая прошивка — временная беда, хоронить по ней режим нельзя.
    [Fact]
    public void МолчащаяПрошивка_НеХоронитРежим()
    {
        _mifs.SetPerfModeResult = false;
        _mifs.Mode = null;              // GetPerfMode тоже не отвечает
        bool failed = false;
        _c.FirmwareFailed = () => failed = true;

        _c.SetMode(PerfMode.Turbo);

        _cfg.RejectedModes.Should().BeNull("это осечка связи, а не отказ железа");
        failed.Should().BeTrue();
    }

    [Fact]
    public void SetModeVisible_UpdatesVisibleModes_AndNotifies()
    {
        _c.SetModeVisible(PerfMode.Eco, false);

        _c.VisibleModes.Should().Equal(
            PerfMode.Quiet, PerfMode.Balance, PerfMode.Auto, PerfMode.Turbo, PerfMode.FullSpeed);
        _c.HiddenModesFor(_power.IsOnline).Should().Equal(PerfMode.Eco);
        _events.Should().Equal("modes-reloaded");
    }

    // ---- XIC-65: видимость своя у сети и у батареи ----

    [Fact]
    public void Скрытие_ОтБатареи_НеТрогаетНаборОтСети()
    {
        // ровно просьба тестера: «Полная мощность» от батареи всё равно не включится,
        // а в розетке она нужна — значит прятать её надо только у одного источника
        _power.IsOnline = false;
        _c.SetModeVisible(PerfMode.FullSpeed, visible: false);

        _c.HiddenModesFor(online: false).Should().Equal(PerfMode.FullSpeed);
        _c.HiddenModesFor(online: true).Should().BeEmpty();
        _c.VisibleModes.Should().NotContain(PerfMode.FullSpeed);
    }

    [Fact]
    public void СменаПитания_ПересобираетНабор()
    {
        _power.IsOnline = false;
        _c.SetModeVisible(PerfMode.FullSpeed, visible: false);
        _events.Clear();

        _power.IsOnline = true;
        _c.ReloadModeVisibility();

        _c.VisibleModes.Should().Contain(PerfMode.FullSpeed, "в розетке этот режим виден");
        _events.Should().Equal("modes-reloaded");
    }

    [Fact]
    public void СменаПитания_БезИзмененийНабора_НеДёргаетUi()
    {
        _power.IsOnline = true;
        _events.Clear();

        _c.ReloadModeVisibility();

        _events.Should().BeEmpty("состав тот же — перерисовывать меню и панель незачем");
    }

    [Fact]
    public void Минимум_ДваРежима_СчитаетсяОтдельноДляКаждогоИсточника()
    {
        // от батареи прячем всё, что можно: должны остаться два
        _power.IsOnline = false;
        foreach (var m in AppController.AllModes) _c.SetModeVisible(m, visible: false);

        _c.VisibleModes.Count.Should().Be(ModeVisibility.Minimum);
        _c.HiddenModesFor(online: true).Should().BeEmpty("от сети мы ничего не прятали");
        _c.CanHideModeFor(online: true).Should().BeTrue();
        _c.CanHideModeFor(online: false).Should().BeFalse();
    }

    // Минимум два: последние два режима скрыть нельзя — иначе переключать не на что.
    [Fact]
    public void SetModeVisible_НеДаётСкрытьПоследниеДва()
    {
        foreach (var m in AppController.AllModes) _c.SetModeVisible(m, false);

        _c.VisibleModes.Should().HaveCount(ModeVisibility.Minimum);
        _c.CanHideMode.Should().BeFalse();
    }

    [Fact]
    public void SetModeVisible_ВозвращаетСкрытыйОбратно()
    {
        _c.SetModeVisible(PerfMode.Turbo, false);
        _events.Clear();

        _c.SetModeVisible(PerfMode.Turbo, true);

        _c.VisibleModes.Should().Contain(PerfMode.Turbo);
        _events.Should().Equal("modes-reloaded");
    }

    // ---- Честная обратная связь (Фаза 6.2): прошивка отказала → конфиг не трогаем,
    // «успех» не показываем, UI получает FirmwareFailed ----

    [Fact]
    public void ToggleCare_FirmwareFailure_KeepsConfigAndReportsError()
    {
        bool failed = false;
        _c.FirmwareFailed = () => failed = true;
        _mifs.ThrowOnSetChargeLimit = true;
        _cfg.TravelMode = true;

        _c.ToggleCare(true);

        _cfg.ChargeCare.Should().BeFalse("состояние прошивки не изменилось — конфиг не трогаем");
        _cfg.TravelMode.Should().BeTrue("«в дорогу» не отменяем, если команда не прошла");
        _events.Should().BeEmpty("оптимистичный «успех» не показываем");
        failed.Should().BeTrue();
    }

    [Fact]
    public void SetTravel_FirmwareFailure_KeepsTravelOff()
    {
        bool failed = false;
        _c.FirmwareFailed = () => failed = true;
        _cfg.ChargeCare = true;
        _mifs.ThrowOnSetChargeLimit = true;

        _c.SetTravel(true);

        _cfg.TravelMode.Should().BeFalse();
        _events.Should().BeEmpty();
        failed.Should().BeTrue();
    }

    [Fact]
    public void SetMode_FirmwareRejects_DoesNotRememberAndReportsError()
    {
        bool failed = false;
        _c.FirmwareFailed = () => failed = true;
        _mifs.SetPerfModeResult = false; // прошивка вернула отказ (напр. Full-speed на батарее)
        _cfg.RestoreMode = true;

        _c.SetMode(PerfMode.Turbo);

        _cfg.StartPerfMode.Should().BeNull("непринятый режим не запоминаем");
        _events.Should().BeEmpty();
        failed.Should().BeTrue();
    }

    // ---- Стратегии старта ----

    [Fact]
    public void StartStrategy_AreMutuallyExclusive()
    {
        _mifs.Mode = PerfMode.Turbo;

        _c.SetStartStrategy(StartStrategy.Restore);
        (_cfg.RestoreMode, _cfg.ForceStartMode, _cfg.PowerProfiles).Should().Be((true, null, false));
        _cfg.StartPerfMode.Should().Be(PerfMode.Turbo, "при первом включении запоминаем текущий режим");

        _c.SetStartStrategy(StartStrategy.Pin);
        (_cfg.RestoreMode, _cfg.ForceStartMode, _cfg.PowerProfiles).Should().Be((false, PerfMode.Turbo, false));

        _c.SetStartStrategy(StartStrategy.Profiles);
        (_cfg.RestoreMode, _cfg.ForceStartMode, _cfg.PowerProfiles).Should().Be((false, null, true));

        _c.SetStartStrategy(StartStrategy.None);
        (_cfg.RestoreMode, _cfg.ForceStartMode, _cfg.PowerProfiles).Should().Be((false, null, false));
    }

    [Fact]
    public void CurrentStartStrategy_MirrorsSetStrategy()
    {
        _mifs.Mode = PerfMode.Turbo;
        _c.CurrentStartStrategy.Should().Be(StartStrategy.None);

        foreach (var s in new[] { StartStrategy.Restore, StartStrategy.Pin, StartStrategy.Profiles, StartStrategy.None })
        {
            _c.SetStartStrategy(s);
            _c.CurrentStartStrategy.Should().Be(s, "радио-карточки настроек рисуются по этому свойству");
        }
    }

    [Fact]
    public void PinStrategy_CannotPinAuto()
    {
        _mifs.Mode = PerfMode.Auto;

        _c.SetStartStrategy(StartStrategy.Pin);

        _cfg.ForceStartMode.Should().BeNull("Авто закреплять нечего");
    }

    // ---- Профили ----

    [Fact]
    public void SetProfileMode_CurrentPower_AppliesImmediately()
    {
        _power.IsOnline = true;

        _c.SetProfileMode(ac: true, PerfMode.Turbo);

        _cfg.AcPerfMode.Should().Be(PerfMode.Turbo);
        _mifs.PerfModeCalls.Should().Equal(PerfMode.Turbo);
        _events.Should().Equal("profile-applied");
    }

    [Fact]
    public void SetProfileMode_OtherPower_OnlySaves()
    {
        _power.IsOnline = true;

        _c.SetProfileMode(ac: false, PerfMode.Quiet); // профиль батареи, а мы на сети

        _cfg.BatteryPerfMode.Should().Be(PerfMode.Quiet);
        _mifs.PerfModeCalls.Should().BeEmpty();
        _events.Should().BeEmpty();
    }

    [Fact]
    public void SetProfileMode_Rejected_FallsBackToAuto()
    {
        _power.IsOnline = false;
        _mifs.SetPerfModeResult = false;

        _c.SetProfileMode(ac: false, PerfMode.FullSpeed); // Full-speed на батарее не примут

        _mifs.PerfModeCalls.Should().Equal(PerfMode.FullSpeed, PerfMode.Auto);
    }

    // ---- Герцовка (только выключение — включение дёргает живой ChangeDisplaySettings) ----

    [Fact]
    public void ToggleAutoHz_Off_SavesAndNotifies()
    {
        _cfg.AutoRefreshRate = true;
        _c.AutoHzChanged = on => _events.Add($"hz:{on}");

        _c.ToggleAutoHz(false);

        _cfg.AutoRefreshRate.Should().BeFalse();
        _events.Should().Equal("hz:False");
    }

    // «Управление частотой» как фича — только флаг + колбэк; AutoRefreshRate держим выключенным,
    // чтобы не дёрнуть живой ChangeDisplaySettings (тот же приём, что и с ToggleAutoHz выше).
    [Fact]
    public void ToggleRefreshRateFeature_Off_SavesAndNotifies()
    {
        _cfg.RefreshRateFeature = true;
        _cfg.AutoRefreshRate = false;
        bool changed = false;
        _c.RefreshRateFeatureChanged = () => changed = true;

        _c.ToggleRefreshRateFeature(false);

        _cfg.RefreshRateFeature.Should().BeFalse();
        changed.Should().BeTrue();
    }

    [Fact]
    public void ToggleRefreshRateFeature_On_SavesAndNotifies()
    {
        _cfg.RefreshRateFeature = false;
        _cfg.AutoRefreshRate = false;
        bool changed = false;
        _c.RefreshRateFeatureChanged = () => changed = true;

        _c.ToggleRefreshRateFeature(true);

        _cfg.RefreshRateFeature.Should().BeTrue();
        changed.Should().BeTrue();
    }

    // Скрытие фичи гасит активную авто-герцовку (прецедент ToggleOwlFeature/Awake): иначе
    // флаг оставался бы «взведённым» без UI — OSD питания врал бы «• N Гц», а повторное
    // включение фичи молча возобновляло бы переключения. AcRefreshRate=0 — чтобы фоновое
    // восстановление сеть-частоты упёрлось в guard Apply (hz<=0) и не тронуло живой экран.
    [Fact]
    public void ToggleRefreshRateFeature_Off_DisarmsActiveAutoHz()
    {
        _cfg.RefreshRateFeature = true;
        _cfg.AutoRefreshRate = true;
        _cfg.AcRefreshRate = 0;

        _c.ToggleRefreshRateFeature(false);

        _cfg.RefreshRateFeature.Should().BeFalse();
        _cfg.AutoRefreshRate.Should().BeFalse("скрытая фича не должна оставлять авто-герцовку взведённой");
    }

    // ---- Цель «В дорогу» (XIC-113) ----

    [Fact]
    public void SetTravel_On_UsesTravelTarget()
    {
        _cfg.ChargeCare = true;
        _cfg.CareLimitPercent = 60;
        _cfg.TravelLimitPercent = 80;

        _c.SetTravel(true);

        _mifs.ChargeLimitCalls.Should().Equal(80);
        _cfg.TravelMode.Should().BeTrue();
    }

    [Fact]
    public void SetTravelLimit_WhileTravelOff_OnlyRemembers()
    {
        _cfg.ChargeCare = true;
        _cfg.CareLimitPercent = 60;

        _c.SetTravelLimit(70);

        _cfg.TravelLimitPercent.Should().Be(70);
        _mifs.ChargeLimitCalls.Should().BeEmpty("режим не активен — прошивку не трогаем");
        _events.Should().BeEmpty("смена цели в настройках — не повод для OSD «защита включена»");
    }

    [Fact]
    public void SetTravelLimit_WhileTravelOn_AppliesToFirmware()
    {
        _cfg.ChargeCare = true;
        _cfg.TravelMode = true;
        _cfg.CareLimitPercent = 60;

        _c.SetTravelLimit(80);

        _mifs.ChargeLimitCalls.Should().Equal(80);
        _cfg.TravelLimitPercent.Should().Be(80);
    }

    [Fact]
    public void SetTravelLimit_FirmwareRejects_KeepsOldTarget()
    {
        _cfg.ChargeCare = true;
        _cfg.TravelMode = true;
        _cfg.CareLimitPercent = 50;
        _mifs.SetChargeLimitResult = false;
        bool failed = false;
        _c.FirmwareFailed = () => failed = true;

        _c.SetTravelLimit(70);

        _cfg.TravelLimitPercent.Should().Be(100);
        failed.Should().BeTrue();
    }

    [Theory]
    [InlineData(60)]   // не выше порога «беречь»
    [InlineData(90)]   // уровня нет в наборе прошивки
    public void SetTravelLimit_InvalidChoice_Ignored(int percent)
    {
        _cfg.ChargeCare = true;
        _cfg.CareLimitPercent = 60;

        _c.SetTravelLimit(percent);

        _cfg.TravelLimitPercent.Should().Be(100);
        _mifs.ChargeLimitCalls.Should().BeEmpty();
    }

    [Fact]
    public void SetCareLimit_AboveTravelTarget_WhileTravelOn_RaisesFirmwareTo100()
    {
        _cfg.ChargeCare = true;
        _cfg.TravelMode = true;
        _cfg.CareLimitPercent = 60;
        _cfg.TravelLimitPercent = 70;

        _c.SetCareLimit(80);   // цель 70 уже не выше порога → гасится к 100

        _mifs.ChargeLimitCalls.Should().Equal(100);
        _cfg.CareLimitPercent.Should().Be(80);
        _cfg.TravelPercent().Should().Be(100);
    }
}
