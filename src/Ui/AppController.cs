using XiControl.Config;
using XiControl.Localization;
using XiControl.SystemIntegration;
using XiControl.Wmi;

namespace XiControl.Ui;

/// <summary>
/// Командный слой приложения: все Set*/Toggle*-операции (заряд, «в дорогу», режимы,
/// стратегии старта, профили, герцовка, сова, автозапуск, язык, тачпад/экран).
/// Ядро сообщает результат именованными колбэками — UI (TrayApp) решает, что показать
/// (OSD/панель/значок). Меню, панель, роутер и окно настроек зовут одни и те же методы.
/// </summary>
public sealed class AppController
{
    private readonly IMifsClient _mifs;
    private readonly AppConfig _cfg;
    private readonly IPowerEvents _power;
    private readonly ILocalizer _loc;
    private readonly ChargeGuard _charge;
    private readonly RefreshRateGuard _hz;
    private readonly PowerProfileGuard _profiles;
    private readonly BrightnessCapGuard _capGuard;
    private readonly AutoBrightnessGuard _autoGuard;
    private readonly AlsWatcher _als;
    private readonly TravelChargeMonitor _travel;
    private readonly TouchpadControl _touchpad;
    private readonly TouchscreenControl _touchscreen;
    private readonly TouchpadDeadZone _deadZone;
    private readonly TouchpadEdgeSliders _edges;
    private readonly TouchpadHaptics? _haptics;
    private readonly TouchpadHeavyPress? _heavy;
    private readonly PowerModeSync? _modeSync;  // режим питания Windows вместе с режимом (XIC-96)

    private PerfMode[] _modes = [];
    private bool _autoStart;   // кэш состояния автозапуска (не дёргаем schtasks на каждое меню)

    // Все режимы по нарастанию мощности — этот же порядок задаёт цикл Mi-кнопки
    // и список в комбо профилей питания (вкладка «Производительность»).
    internal static readonly PerfMode[] AllModes =
        [PerfMode.Eco, PerfMode.Quiet, PerfMode.Balance, PerfMode.Auto, PerfMode.Turbo, PerfMode.FullSpeed];

    // --- уведомления для UI: ядро сообщает «что случилось», не «что показать» ---
    public Action<bool>? CareChanged;          // защита заряда переключена пользователем
    public Action<bool>? TravelChanged;        // «в дорогу» вкл/выкл пользователем
    public Action? TravelCancelled;            // тихий сброс «в дорогу» (отключили зарядник)
    public Action<PerfMode>? ModeSet;          // явный выбор режима (меню/настройки)
    public Action<PerfMode>? ModeCycled;       // переключение по кольцу (Mi-кнопка/клавиша)
    public Action? ProfileModeApplied;         // режим применён из-за смены профиля питания
    public Action? ModesReloaded;              // набор видимых режимов изменился
    public Action<bool>? AutoHzChanged;        // авто-герцовка вкл/выкл
    public Action<bool>? AutoBrightnessChanged; // авто-яркость вкл/выкл
    public Action? RefreshRateFeatureChanged;  // фича «управление частотой» показана/скрыта
    public Action? OwlFeatureChanged;          // фича «сова» показана/скрыта
    public Action? AwakeChanged;               // сам режим совы переключён
    public Action? LanguageChanged;            // язык интерфейса сменился
    public Action? FlyoutThemeChanged;         // тема панелей/OSD сменилась — перерисовать видимые
    public Action<bool>? TouchpadToggled;      // тачпад вкл/выкл (колбэк с фонового потока!)
    public Action<bool>? TouchscreenToggled;   // сенсорный экран вкл/выкл (тоже фон)
    public Action? FirmwareFailed;             // команда прошивке не прошла — UI показывает честную ошибку
    public Action? TouchpadHeavyPressed;       // сильное нажатие на тачпад (поток касаний!) — XIC-78
    public Action<EdgeLevel, int>? EdgeLevelChanged;      // яркость/громкость с края тачпада, уровень для индикатора (поток воркера!) — XIC-97
    public Action<EdgeLevel, int>? LevelChangedElsewhere; // чужая правка (Fn, приложение; уровень или −1) — индикатор уступает окну Windows

    public AppController(IMifsClient mifs, AppConfig cfg, IPowerEvents power, ILocalizer loc,
        ChargeGuard charge, RefreshRateGuard hz, PowerProfileGuard profiles, BrightnessCapGuard capGuard,
        AutoBrightnessGuard autoGuard, AlsWatcher als,
        TravelChargeMonitor travel, TouchpadControl touchpad, TouchscreenControl touchscreen,
        TouchpadDeadZone deadZone, TouchpadEdgeSliders edges,
        TouchpadHaptics? haptics = null, TouchpadHeavyPress? heavy = null, PowerModeSync? modeSync = null)
    {
        _mifs = mifs;
        _cfg = cfg;
        _power = power;
        _loc = loc;
        _charge = charge;
        _hz = hz;
        _profiles = profiles;
        _capGuard = capGuard;
        _autoGuard = autoGuard;
        _als = als;
        _als.LuxChanged += _autoGuard.OnLux; // датчик → авто-яркость (оба живут в DI весь сеанс)
        _als.LuxLost += _autoGuard.ForgetLux; // проснулись — свет до сна устарел (XIC-76)
        _travel = travel;
        _touchpad = touchpad;
        _touchscreen = touchscreen;
        _deadZone = deadZone;
        _edges = edges;
        _haptics = haptics; // null в тестах: юниты не должны писать в настоящий тачпад
        _heavy = heavy;     // тоже null в тестах — касаний настоящего тачпада там нет
        _modeSync = modeSync; // null в тестах: живой overlay питания юнитами не трогаем
        if (_heavy is not null) _heavy.Pressed += () => TouchpadHeavyPressed?.Invoke();
        // индикатор краёв тачпада (XIC-97): свои шаги — показать, чужие правки — уступить окну Windows
        _edges.BrightnessChanged += level =>
        {
            if (_cfg.TouchpadEdgeLevelOsd) EdgeLevelChanged?.Invoke(EdgeLevel.Brightness, level);
        };
        _edges.VolumeChanged += level => EdgeLevelChanged?.Invoke(EdgeLevel.Volume, level);
        _edges.VolumeChangedElsewhere += () => LevelChangedElsewhere?.Invoke(EdgeLevel.Volume, -1);
        _profiles.BrightnessObserved = level => LevelChangedElsewhere?.Invoke(EdgeLevel.Brightness, level);
        ApplyModeVisibility();
    }

    /// <summary>Видимые режимы по нарастанию мощности (Эко/Полная скрываются настройками).</summary>
    public IReadOnlyList<PerfMode> VisibleModes => _modes;

    /// <summary>Автозапуск включён (кэш; реальное состояние уточняется в фоне на старте).</summary>
    public bool AutoStartEnabled => _autoStart;

    /// <summary>
    /// Стартовая бизнес-логика (зовёт TrayApp.Start): кэш автозапуска, ре-арм guard-ов,
    /// возобновление «в дорогу», режим при старте, восстановление совы, страховка тачпада/экрана.
    /// </summary>
    public void Startup()
    {
        // пока показываем состояние из конфига; реальное уточняем в фоне —
        // schtasks /query может блокировать до 10 с, старту это ни к чему
        _autoStart = _cfg.AutoStart;
        Task.Run(() =>
        {
            // до IsEnabled: задача на учётку процесса (защита администратора, до XIC-111) не считается
            Safe(() => { AutoStart.AdoptStrayTask(); return true; }, true);
            _autoStart = Safe(AutoStart.IsEnabled, _cfg.AutoStart);
            // самопочинка: после обновления/переноса exe задача указывает на пропавший путь
            // и молча не стартует — пересоздаём на текущий exe
            if (_autoStart) Safe(() => { AutoStart.RepairIfBroken(); return true; }, true);
            // то же для ярлыка в «Пуске» (XIC-106): нет ярлыка — ничего не создаём
            Safe(() => { StartMenuShortcut.RepairIfBroken(); return true; }, true);
            // режимы панели — в журнал: по log.txt тестера с чужой моделью сразу видно, что отдал
            // драйвер (например, 164 вместо 165 при дробных 164,9 Гц) — XIC-107
            int[] rates = RefreshRate.Supported();
            Log.Write(rates.Length > 0 ? $"RefreshRate: режимы панели {string.Join('/', rates)} Гц"
                                       : "RefreshRate: панель не отдала режимы");
            // домены DPTF — туда же и по той же причине: имён у них нет, и какой из них ядро на
            // чужой модели, видно только по цифрам (XIC-105). Заодно наполняет список в настройках
            using var dptf = new DptfTemperature();
            if (dptf.ReadDomains() is { } domains)
                Log.Write($"DPTF: домены {DptfDomains.Describe(domains)}" +
                          (_cfg.TemperatureDomain is int sel ? $"; выбран _{sel}" : "; выбран самый горячий"));
        });

        // Тактильные настройки тачпада живут в нём самом — только прочитать для вкладки
        // (запрос, который PC Manager шлёт на каждом своём старте); пишем лишь по выбору человека
        if (_haptics is { } haptics) Task.Run(() => TouchpadHaptics = Safe(haptics.Read, null));

        // ложное «аппаратного лимита нет» из прошлых версий — снять, если прошивка говорит «есть» (XIC-100)
        if (_cfg.ChargeLimitUnsupported) Task.Run(HealChargeSupport);

        // Страж заряда и авто-герцовка: применить желаемое состояние на старте
        _charge.Reapply();
        _hz.Reapply();

        // «В дорогу»: следим за достижением 100%. Если стартовали посреди режима — на зарядке
        // продолжаем ждать, иначе (уже отключены) сбрасываем: режим живёт только на зарядке.
        if (_cfg.TravelMode)
        {
            if (_power.IsOnline) _travel.Rearm();
            else { _cfg.TravelMode = false; _cfg.Save(); }
        }

        // Режим при старте (прошивка сбрасывает его на ребуте):
        //  • PowerProfiles → применить профиль текущего питания (режим + яркость);
        //  • иначе RestoreMode → восстановить последний выбранный (если он ещё видим), иначе Auto;
        //  • иначе, если задан ForceStartMode (только правкой конфига) → принудительно его.
        if (_cfg.PowerProfiles)
        {
            _profiles.Reapply();
        }
        else if (_cfg.RestoreMode)
        {
            if (_cfg.StartPerfMode is PerfMode saved)
                ApplyStartMode(_modes.Contains(saved) ? saved : PerfMode.Auto);
        }
        else if (_cfg.ForceStartMode is PerfMode forced)
        {
            ApplyStartMode(forced);
        }

        // «Запоминать яркость» — самостоятельная опция (без профилей): применить яркость
        // текущего питания на старте (при профилях это уже сделал _profiles.Reapply выше).
        if (_cfg.RememberBrightness && !_cfg.PowerProfiles) _profiles.Reapply();

        // Лимит яркости (XIC-29): превышение на старте сводится тем же вежливым механизмом.
        // Reapply выше уже сверяется сам; отдельная сверка нужна, когда включён только лимит.
        if (_cfg.BrightnessCapEnabled && !_cfg.RememberBrightness && !_cfg.PowerProfiles)
            Task.Run(_capGuard.Evaluate);

        // Авто-яркость (XIC-30): датчик активируем всегда (вкладке «Экран» надо знать, показывать
        // ли фичу), а стримит он только по спросу (XIC-84); первые люксы придут событием и сами
        // дадут сверку через дебаунс. Кривые сеем и здесь: фичу могли включить правкой
        // config.json мимо SetAutoBrightness.
        if (_cfg.AutoBrightness) SeedCurves();
        _als.SetDemand(_cfg.AutoBrightness);
        _als.Start();

        // Режим питания Windows (XIC-96): режим на старте уже применён выше — сверить с ним.
        // Профиль питания применяется на пуле и сверится сам по ModeApplied.
        _modeSync?.Request();

        // Краевые ползунки тачпада (XIC-61): реестр на старте НЕ трогаем (зоны там уже лежат
        // с прошлого включения), поднимаем только чтение касаний.
        _edges.Start();
        // Сильное нажатие (XIC-78): то же — только чтение касаний, в тачпад на старте не пишем
        _heavy?.Start();

        // «Режим совы»: восстановить после сбоя, включить заново, либо погасить, если фичу отключили
        if (_cfg.Awake && !_cfg.OwlMode) { AwakeMode.Disable(_cfg); _cfg.Awake = false; _cfg.Save(); }
        // не включилась — не притворяемся: в меню и панели сова честно выключена (XIC-82)
        else if (_cfg.Awake) { _cfg.Awake = AwakeMode.Enable(_cfg); _cfg.Save(); }
        else if (_cfg.AwakeSavedLidAc is not null) { AwakeMode.Disable(_cfg); _cfg.Save(); }

        // Страховка «не залипает»: если тачпад/экран пришлось отключить персистентно,
        // после перезагрузки включаем их сами (в фоне — PnP-вызовы небыстрые). Решение
        // «включать или оставить» принимает сам RestoreAfterBoot по флагу намерения.
        // Мягко погашенное после перезагрузки возвращается само — его, наоборот, гасим снова,
        // если просили «помнить выключенным» (XIC-79); решает тот же RestoreAfterBoot.
        //
        // Тумблер фичи здесь намеренно НЕ спрашивается, хотя напрашивается. Выключенная фича
        // убирает устройство из меню и панели — то есть ровно тот путь, которым его можно
        // включить обратно. Пропустив восстановление, мы оставили бы человека без тачпада с
        // единственным выходом через Диспетчер устройств. «Оставить выключенным» — это
        // отдельное намерение (TouchpadKeepOff / TouchscreenKeepOff), а не побочный эффект
        // спрятанной кнопки (XIC-53).
        if (_cfg.TouchpadPersistOff || _cfg.TouchpadSoftOff)
            Task.Run(() => Safe(() => { _touchpad.RestoreAfterBoot(); return true; }, false));
        if (_cfg.TouchscreenPersistOff || _cfg.TouchscreenSoftOff)
            Task.Run(() => Safe(() => { _touchscreen.RestoreAfterBoot(); return true; }, false));
    }

    /// <summary>Завершение работы: вернуть действие крышки; флаг Awake в конфиге не трогаем —
    /// при следующем запуске режим включится снова. Возвращаем и без Awake, если осталась запись
    /// восстановления (прошлый возврат не удался) — XIC-82.</summary>
    public void Shutdown()
    {
        if (_cfg.Awake || _cfg.AwakeSavedLidAc is not null) { AwakeMode.Disable(_cfg); _cfg.Save(); }
        _edges.Stop();
        _heavy?.Dispose();
    }

    // ---- Заряд и «в дорогу» ----

    /// <summary>Переключить лимит заряда «беречь X% ↔ 100%» (текущий читается из прошивки).</summary>
    public void ToggleCharge()
    {
        int cur = Safe(() => _mifs.GetChargeLimit(), _cfg.ChargeCare ? _cfg.CarePercent() : 100) ?? 100;
        ToggleCare(cur >= 100);   // сейчас 100 → включить «беречь X%»; иначе → 100
    }

    /// <summary>
    /// Принять порог заряда из прошивки: внешнюю смену (Xiaomi PC Manager, чужая утилита) мы иначе
    /// не заметим — канала уведомления в MIFS нет. Зовётся в момент показа панели и пересборки меню
    /// трея, поэтому фонового опроса не появляется.
    /// <para>Принимаем ТОЛЬКО валидный порог &lt; 100: другой уровень EC сам не породит — это всегда
    /// чей-то осознанный SET. А вот «100%» неотличим от транзиента: EC теряет лимит после сна/смены
    /// питания, и до ре-арма ChargeGuard (дебаунс 1.5 с) читается как 100. Принять его = сбросить
    /// ChargeCare в конфиге и разоружить гард навсегда (панель, открытая сразу после resume/выдёргивания
    /// зарядника, молча убивала бы защиту). Внешнее «выключить» гард всё равно перебивает на следующем
    /// событии питания — это документированное поведение, поэтому «100» честно игнорируем.</para>
    /// <para><see cref="CareChanged"/> здесь намеренно НЕ дёргаем: это не действие пользователя, а
    /// подхват чужого. При скрытой панели TrayApp показывает на это событие OSD — то есть всплывашка
    /// вылетала бы на каждое открытие панели. Панель и меню и так рисуются сразу после вызова.</para>
    /// </summary>
    /// <returns><c>true</c> — значение приняли, конфиг изменился.</returns>
    public bool SyncCareFromFirmware()
    {
        // «В дорогу» намеренно держит 100% при включённой защите — это наше состояние, не внешнее
        if (_cfg.TravelMode) return false;
        if (Safe<int?>(() => _mifs.GetChargeLimit(), null) is not int live) return false;
        if (live >= 100 || Mifs.ChargeCodeForPercent(live) is null) return false;

        bool changed = false;
        if (!_cfg.ChargeCare) { _cfg.ChargeCare = true; changed = true; }
        if (live != _cfg.CareLimitPercent) { _cfg.CareLimitPercent = live; changed = true; }
        if (!changed) return false;

        Log.Write($"Заряд: принят порог прошивки — беречь {live}%");
        _cfg.Save();
        return true;
    }

    /// <summary>Установить «беречь батарею» (порог X% из настроек) либо 100%. Ручная смена отменяет
    /// «В дорогу». Прошивка не приняла → конфиг не трогаем (реальное состояние не изменилось) и честно
    /// сообщаем об ошибке вместо оптимистичного «успеха» (Фаза 6.2).</summary>
    public void ToggleCare(bool on)
    {
        int percent = on ? _cfg.CarePercent() : 100;
        if (!ApplyChargeLimit(percent)) { FirmwareFailed?.Invoke(); return; }
        if (_cfg.TravelMode) { _cfg.TravelMode = false; _travel.Rearm(); }
        _cfg.ChargeCare = on;
        _cfg.Save();
        CareChanged?.Invoke(on);
    }

    /// <summary>Сменить порог «беречь батарею» (%). На железе применяем сразу, только если защита
    /// сейчас активна и не перебита «В дорогу»; иначе порог просто запоминается до включения.
    /// Прошивка отвергла уровень (модель его не держит) → откатываем выбор и честно сообщаем.</summary>
    public void SetCareLimit(int percent)
    {
        if (Mifs.ChargeCodeForPercent(percent) is null) return;   // не пишем вслепую неизвестный уровень
        if (_cfg.ChargeCare && !_cfg.TravelMode
            && !ApplyChargeLimit(percent)) { FirmwareFailed?.Invoke(); return; }
        // «В дорогу» до 70%, а «беречь» подняли до 80 → цель поездки уже не выше порога и
        // гасится к 100 (TravelPercent): прошивке, которая сейчас держит 70, это нужно сказать
        int travelWas = _cfg.TravelPercent();
        int careWas = _cfg.CareLimitPercent;
        _cfg.CareLimitPercent = percent;
        if (_cfg.TravelMode && _cfg.TravelPercent() != travelWas && !ApplyChargeLimit(_cfg.TravelPercent()))
        {
            _cfg.CareLimitPercent = careWas;
            FirmwareFailed?.Invoke();
            return;
        }
        _cfg.Save();
        CareChanged?.Invoke(_cfg.ChargeCare);   // обновить подписи (панель/меню/значок)
    }

    /// <summary>«В дорогу»: временный заряд до цели из настроек (100% или пресет выше «беречь X%»,
    /// XIC-113) поверх «беречь X%». Доступно только при базовом ChargeCare=true (при постоянном
    /// 100% смысла нет).</summary>
    public void SetTravel(bool on)
    {
        if (on && !_cfg.ChargeCare) return;
        // on → поднять порог до цели поездки; off → вернуть базовый порог X%.
        // Сначала прошивка: не приняла → состояние не изменилось, конфиг не трогаем (6.2)
        if (!ApplyChargeLimit(on ? _cfg.TravelPercent() : _cfg.CarePercent())) { FirmwareFailed?.Invoke(); return; }
        _cfg.TravelMode = on;
        _cfg.Save();
        _travel.Rearm();
        TravelChanged?.Invoke(on);
    }

    /// <summary>Сменить цель «В дорогу», % (XIC-113). Режим сейчас активен → применяем на железе
    /// сразу и перевзводим ожидание «дозарядились»; иначе цель просто запоминается до включения.
    /// Прошивка отвергла уровень → выбор не сохраняем и честно сообщаем (как <see cref="SetCareLimit"/>).</summary>
    public void SetTravelLimit(int percent)
    {
        if (!AppConfig.IsTravelChoice(percent, _cfg.CarePercent())) return;
        if (_cfg.TravelMode && _cfg.ChargeCare && percent != _cfg.TravelPercent()
            && !ApplyChargeLimit(percent)) { FirmwareFailed?.Invoke(); return; }
        _cfg.TravelLimitPercent = percent;
        _cfg.Save();
        // меню и панель перечитают цель при следующем показе; OSD «защита включена» здесь не к месту
        if (_cfg.TravelMode) _travel.Rearm();
    }

    /// <summary>
    /// Написать порог в прошивку и заодно ЗАПОМНИТЬ, умеет ли эта машина такое вообще (XIC-74).
    /// Единственная точка, где приложение ставит лимит по воле человека, поэтому и вывод
    /// делается здесь: успех — группа 0x10/0x02 есть. А вот отказ сам по себе ничего не значит
    /// (XIC-100): прошивка могла отвергнуть ОДИН уровень (другие работают), а WMI — споткнуться
    /// разово. Поэтому после отказа спрашиваем прошивку прямо, чтением: «команды нет» (0xE0,
    /// диалект без группы — так на TM2113) — вот признак модели без лимита. Исключение и «не
    /// смогли спросить» не учат ничему. Гадать по названию модели не нужно, железо отвечает само.
    ///
    /// Сверка ChargeGuard сюда НЕ ходит намеренно: она переустанавливает лимит по событиям
    /// питания, и разовый сбой на просыпающемся EC пометил бы рабочую машину как «не умеет».
    /// Учимся только на явном действии пользователя.
    /// </summary>
    private bool ApplyChargeLimit(int percent)
    {
        bool ok;
        try { ok = _mifs.SetChargeLimit(percent); }
        catch (Exception ex) { Log.Ex("AppController.ApplyChargeLimit", ex); return false; } // не спросили — не учимся

        bool? supported = ok ? true : Safe<bool?>(() => _mifs.IsChargeLimitSupported(), null);
        if (!ok && supported == true)
            Log.Write($"Заряд: прошивка отвергла уровень {percent}% — модель его не держит, лимит при этом есть");
        LearnChargeSupport(supported);
        return ok;
    }

    /// <summary>Запомнить, есть ли на модели аппаратный порог; null — вывода нет, конфиг не трогаем.</summary>
    private void LearnChargeSupport(bool? supported)
    {
        if (supported is not bool s || s == !_cfg.ChargeLimitUnsupported) return; // вывод не изменился
        _cfg.ChargeLimitUnsupported = !s;
        _cfg.Save();
        Log.Write(s
            ? "Заряд: порог заряда на модели есть — аппаратный лимит работает"
            : "Заряд: команды порога заряда на этой модели нет — аппаратного лимита нет");
    }

    /// <summary>
    /// Старт: ложно выученное «лимита нет» не должно пережить перезапуск (XIC-100). Только
    /// снимаем — чтение говорит «есть»; ставить на старте не будем: вывод «нет» делается лишь
    /// по явному действию человека, а просыпающийся EC может ответить чем угодно.
    /// </summary>
    internal void HealChargeSupport()
    {
        if (!_cfg.ChargeLimitUnsupported) return;
        if (Safe<bool?>(() => _mifs.IsChargeLimitSupported(), null) == true) LearnChargeSupport(true);
    }

    /// <summary>Тихий сброс «В дорогу» (отключили зарядник): ChargeGuard сам вернёт «беречь 80%».</summary>
    public void DisableTravel()
    {
        _cfg.TravelMode = false;
        _cfg.Save();
        _travel.Rearm();
        TravelCancelled?.Invoke();
    }

    // ---- Режимы производительности ----

    /// <summary>Явный выбор режима (меню/панель/настройки). Прошивка отказала (false или
    /// исключение) → не запоминаем и честно сообщаем об ошибке (Фаза 6.2).</summary>
    public void SetMode(PerfMode mode)
    {
        if (!Apply(mode)) { FirmwareFailed?.Invoke(); return; }
        _cfg.RememberMode(mode);
        _modeSync?.Request();
        ModeSet?.Invoke(mode);
    }

    /// <summary>
    /// Режим сменился мимо наших команд (Fn+K, профиль питания) или пришло 0x16 — сверить режим
    /// питания Windows (XIC-96). Своих смен 0x16 тоже касается: TrayApp гасит их эхо для OSD,
    /// поэтому сверка зовётся до этой дедупликации. Лишний вызов ничего не стоит.
    /// </summary>
    public void SyncPowerMode() => _modeSync?.Request();

    /// <summary>Режим питания Windows вместе с режимом ноутбука вкл/выкл (XIC-96). Выключение
    /// возвращает «сбалансированный» там, где стоит записанное нами.</summary>
    public void SetPowerModeSync(bool on)
    {
        _cfg.PowerModeSync = on;
        _cfg.Save();
        if (on) _modeSync?.Request(); else _modeSync?.Undo();
    }

    /// <summary>Служба Xiaomi сама меняет режим питания — пока она запущена, опция недоступна.</summary>
    public bool PowerModeSyncBlocked => _modeSync?.BlockedByService ?? false;

    /// <summary>
    /// Переключить на следующий режим по кругу (Mi-кнопка / клавиша).
    ///
    /// Отвергнутый прошивкой режим цикл не останавливает — пробуем следующий. Иначе кнопка
    /// упирается в первый недоступный НАВСЕГДА: одного отказа мало, чтобы режим спрятался
    /// (нужен отказ и от сети, и от батареи), и до смены питания человек оставался бы с
    /// кнопкой, которая только показывает ошибку.
    /// </summary>
    public void CycleMode()
    {
        var cur = Safe<PerfMode?>(() => _mifs.GetPerfMode(), null) ?? PerfMode.Auto;
        var modes = _modes;                       // снимок: Apply может спрятать режим и пересобрать набор
        int start = Array.IndexOf(modes, cur) is int i && i >= 0 ? i + 1 : 0;

        for (int step = 0; step < modes.Length; step++)
        {
            var next = modes[(start + step) % modes.Length];
            if (next == cur) continue;            // сам в себя не переключаемся
            if (!Apply(next)) continue;

            _cfg.RememberMode(next);
            _modeSync?.Request();
            ModeCycled?.Invoke(next);
            return;
        }
        FirmwareFailed?.Invoke();                 // прошивка отвергла всё, что было предложено
    }

    /// <summary>Применить режим; при явном отказе прошивки — запомнить его (XIC-44).</summary>
    private bool Apply(PerfMode mode)
    {
        if (Safe(() => _mifs.SetPerfMode(mode), false)) return true;
        LearnRejection(mode);
        return false;
    }

    /// <summary>
    /// Отказ отказу рознь. Хоронить режим можно, только когда прошивка ОТВЕТИЛА и показала
    /// другой: молчащая прошивка, занятый EC или ошибка WMI — временное, и запоминать их
    /// значит навсегда отобрать рабочий режим из-за одной случайной осечки.
    ///
    /// Отвергнут и от сети, и от батареи → убираем из видимых. Это и есть всё «автоопределение
    /// набора»: без свипа, без анкеты на модель, без похода в интернет.
    /// </summary>
    private void LearnRejection(PerfMode mode)
    {
        if (Safe<PerfMode?>(() => _mifs.GetPerfMode(), null) is not PerfMode actual || actual == mode)
            return;   // не ответила либо всё-таки применился — это не отказ

        string? bios = Safe<string?>(() => SystemInfo.Current.Bios, null);  // WMI: в тестах и на чужом железе может молчать
        ForgetLearnedOnBiosChange(bios);
        _cfg.RejectedModes ??= [];
        bool online = Safe(() => _power.IsOnline, true);
        if (!ModeLearning.Record(_cfg.RejectedModes, mode, online)) return;   // уже знали

        Log.Write($"Perf: прошивка отвергла {mode} ({ModeLearning.Source(online)}), стоит {actual}");
        _cfg.RejectedModesBios = bios;

        if (ModeLearning.RejectedEverywhere(_cfg.RejectedModes, mode))
        {
            Log.Write($"Perf: {mode} отвергнут на обоих источниках — убираю из видимых");
            // прячем у ОБОИХ источников: режима на этой машине нет вовсе, и показывать его
            // от батареи только потому, что отказ случился в розетке, было бы бессмысленно
            SetModeVisible(mode, visible: false, online: true);
            SetModeVisible(mode, visible: false, online: false);
            return;
        }
        _cfg.Save();
    }

    /// <summary>Обновили BIOS — выученное забываем: набор режимов мог измениться.</summary>
    private void ForgetLearnedOnBiosChange(string? bios)
    {
        if (!ModeLearning.Expired(_cfg.RejectedModesBios, bios)) return;
        Log.Write("Perf: версия BIOS изменилась — забываю выученные отказы режимов");
        _cfg.RejectedModes = null;
    }

    /// <summary>
    /// Показать/скрыть один режим. Последние два скрыть нельзя — набор, из которого нечего
    /// выбирать, бессмысленен; попытка молча игнорируется (UI такой тумблер и не даёт нажать).
    /// </summary>
    public void SetModeVisible(PerfMode mode, bool visible) => SetModeVisible(mode, visible, OnlineNow);

    /// <summary>
    /// То же, но для конкретного источника питания (XIC-65): вкладка настроек правит и тот
    /// набор, который сейчас не активен — человек настраивает «от батареи», сидя в розетке.
    /// </summary>
    public void SetModeVisible(PerfMode mode, bool visible, bool online)
    {
        var bySource = _cfg.HiddenModesBySource ??= ModeVisibility.Split(_cfg.HiddenModes);
        string key = ModeLearning.Source(online);
        var current = ModeVisibility.For(bySource, online);

        var next = ModeVisibility.Toggle(AllModes, current, mode, visible);
        if (next.Length == current.Count && next.All(current.Contains)) return;  // запрет или без изменений

        bySource[key] = [.. next];
        _cfg.Save();
        ApplyModeVisibility();
        ModesReloaded?.Invoke();
    }

    /// <summary>Пересобрать набор под текущий источник питания и сообщить UI (XIC-65).
    /// Зовётся на переходе AC↔батарея: составы у источников разные.</summary>
    public void ReloadModeVisibility()
    {
        var before = _modes;
        ApplyModeVisibility();
        if (before.Length == _modes.Length && before.SequenceEqual(_modes)) return;
        ModesReloaded?.Invoke();
    }

    /// <summary>Скрытые режимы для источника — вкладке настроек, чтобы рисовать два тумблера.</summary>
    public IReadOnlyList<PerfMode> HiddenModesFor(bool online) =>
        ModeVisibility.For(_cfg.HiddenModesBySource, online);

    /// <summary>Сколько режимов останется видимо у источника — для гашения его тумблеров.</summary>
    public bool CanHideModeFor(bool online) =>
        ModeVisibility.CanHide(ModeVisibility.Visible(AllModes, HiddenModesFor(online)).Length);

    /// <summary>Можно ли скрыть ещё один режим (для гашения тумблеров в настройках).</summary>
    public bool CanHideMode => ModeVisibility.CanHide(_modes.Length);

    private bool OnlineNow => Safe(() => _power.IsOnline, true);

    // Применить желаемый стартовый режим; если прошивка не приняла (напр. Full-speed на батарее) — Auto.
    private void ApplyStartMode(PerfMode mode)
    {
        if (!Safe(() => _mifs.SetPerfMode(mode), false))
            Safe(() => _mifs.SetPerfMode(PerfMode.Auto), false);
    }

    // Набор зависит от источника питания (XIC-65) — пересобирается и при смене розетки
    private void ApplyModeVisibility() =>
        _modes = ModeVisibility.Visible(AllModes, ModeVisibility.For(_cfg.HiddenModesBySource, OnlineNow));

    // ---- Стратегия режима при старте ----

    /// <summary>
    /// Текущая стратегия — производная от трёх взаимоисключающих флагов конфига
    /// (порядок проверки = приоритет на случай рассинхрона после ручной правки config.json).
    /// </summary>
    public StartStrategy CurrentStartStrategy =>
        _cfg.PowerProfiles ? StartStrategy.Profiles
        : _cfg.ForceStartMode is not null ? StartStrategy.Pin
        : _cfg.RestoreMode ? StartStrategy.Restore
        : StartStrategy.None;

    /// <summary>Radio в окне настроек → взаимоисключающая логика стратегий старта.</summary>
    public void SetStartStrategy(StartStrategy s)
    {
        switch (s)
        {
            case StartStrategy.None:
                _cfg.RestoreMode = false; _cfg.ForceStartMode = null; _cfg.PowerProfiles = false; _cfg.Save();
                break;
            case StartStrategy.Restore:
                SetStartRestore(true);
                break;
            case StartStrategy.Pin:
                if (_cfg.ForceStartMode is null) PinCurrentStartMode(); // закрепить текущий (Авто закрепить нельзя)
                else { _cfg.RestoreMode = false; _cfg.PowerProfiles = false; _cfg.Save(); }
                break;
            case StartStrategy.Profiles:
                SetPowerProfiles(true);
                break;
        }
    }

    // «Восстанавливать последний» (взаимоисключающе с «закрепить»). При первом включении
    // (StartPerfMode ещё пуст) запоминаем текущий режим сразу — чтобы было что восстанавливать;
    // при повторном значение не трогаем, поэтому вернётся всё как было до отключения.
    private void SetStartRestore(bool on)
    {
        _cfg.RestoreMode = on;
        if (on)
        {
            _cfg.ForceStartMode = null;   // включили восстановление — снимаем закреп
            _cfg.PowerProfiles = false;   // …и профили питания (три стратегии взаимоисключающи)
            if (_cfg.StartPerfMode is null)
                _cfg.StartPerfMode = Safe<PerfMode?>(() => _mifs.GetPerfMode(), null);
        }
        _cfg.Save();
    }

    // «Закрепить текущий режим» — переключатель: уже закреплён → снять (обе галки пустые);
    // не закреплён → закрепить текущий (Авто/не прочитался — закреплять нечего). Закрепление
    // взаимоисключающе гасит «восстанавливать последний».
    private void PinCurrentStartMode()
    {
        if (_cfg.ForceStartMode is not null)
        {
            _cfg.ForceStartMode = null; // снять закреп
        }
        else if (Safe<PerfMode?>(() => _mifs.GetPerfMode(), null) is PerfMode m && m != PerfMode.Auto)
        {
            _cfg.ForceStartMode = m;
            _cfg.RestoreMode = false;
            _cfg.PowerProfiles = false; // закрепили режим — профили питания выключаем
        }
        _cfg.Save();
    }

    // «Профили питания» (взаимоисключающе с «восстанавливать»/«закрепить»): включаем —
    // засеваем текущую яркость в слот текущего питания (чтоб было что вспоминать) и применяем.
    private void SetPowerProfiles(bool on)
    {
        _cfg.PowerProfiles = on;
        if (on)
        {
            _cfg.RestoreMode = false;
            _cfg.ForceStartMode = null;
            if (_cfg.RememberBrightness) SeedCurrentBrightness();
        }
        _cfg.Save();
        if (on) _profiles.Reapply();
    }

    /// <summary>Выбор режима профиля (ac=true — сеть, иначе батарея; mode=null — «не менять»).
    /// Если это профиль текущего питания — применяем сразу для мгновенной обратной связи.</summary>
    public void SetProfileMode(bool ac, PerfMode? mode)
    {
        if (ac) _cfg.AcPerfMode = mode; else _cfg.BatteryPerfMode = mode;
        _cfg.Save();
        if (mode is PerfMode m && ac == _power.IsOnline)
        {
            if (!Safe(() => _mifs.SetPerfMode(m), false))
                Safe(() => _mifs.SetPerfMode(PerfMode.Auto), false);
            _modeSync?.Request();
            ProfileModeApplied?.Invoke();
        }
    }

    // ---- Яркость ----

    /// <summary>Явная установка «запоминать яркость» (окно даёт тумблер, а не переключатель).</summary>
    public void SetRememberBrightness(bool on)
    {
        if (_cfg.RememberBrightness == on) return;
        _cfg.RememberBrightness = on;
        if (on) SeedCurrentBrightness();
        _cfg.Save();
    }

    // Запомнить текущую яркость в слот текущего питания (при включении опции — чтобы был старт).
    private void SeedCurrentBrightness()
    {
        if (Brightness.Get() is not int lvl) return;
        if (_power.IsOnline) _cfg.AcBrightness = lvl;
        else _cfg.BatteryBrightness = lvl;
    }

    /// <summary>Лимит яркости вкл/выкл (XIC-29). Включили — текущее превышение сводится тем же
    /// вежливым механизмом схождения; выключили — guard сам останавливает всё, включая паузу.</summary>
    public void SetBrightnessCap(bool on)
    {
        if (_cfg.BrightnessCapEnabled == on) return;
        _cfg.BrightnessCapEnabled = on;
        _cfg.Save();
        _capGuard.ResetBackoff();
        Task.Run(_capGuard.Evaluate); // сверка читает WMI — не с UI-потока
    }

    /// <summary>Авто-яркость по датчику (XIC-30). Включение сеет дефолтную кривую и гасит
    /// «Запоминать яркость» (кривая заменяет слоты); выключение ничего не трогает —
    /// кривая остаётся в конфиге до следующего раза.</summary>
    public void SetAutoBrightness(bool on)
    {
        if (_cfg.AutoBrightness == on) return;
        _cfg.AutoBrightness = on;
        if (on)
        {
            SeedCurves();
            _cfg.RememberBrightness = false; // взаимоисключение: два хозяина яркости не нужны
        }
        _cfg.Save();
        _als.SetDemand(on);                    // выключили — датчик больше не будим (XIC-84)
        if (on) Task.Run(_autoGuard.Evaluate); // сверка может читать WMI — не с UI-потока
        AutoBrightnessChanged?.Invoke(on);     // клавиша ждёт OSD, настройки — перерисовки панели
    }

    /// <summary>«Обучение кривой» (XIC-37): выкл — правки яркости временные, кривая заморожена;
    /// дальше действует «возврат к выученному» (SetAutoBrightnessRevert).</summary>
    public void SetAutoBrightnessLearning(bool on)
    {
        if (_cfg.AutoBrightnessLearning == on) return;
        _cfg.AutoBrightnessLearning = on;
        _cfg.Save();
        _autoGuard.LearningModeChanged(); // недоигранное схождение/уступка/серия обучения — в мусор
    }

    /// <summary>Режим возврата к выученному (XIC-37): null — всегда, "battery" — только на
    /// батарее, "off" — не возвращать (правка живёт до смены света).</summary>
    public void SetAutoBrightnessRevert(string? mode)
    {
        _cfg.AutoBrightnessRevert = mode;
        _cfg.Save();
        _autoGuard.LearningModeChanged(); // сменили правила на ходу — текущий эпизод неактуален
    }

    // Пустые кривые (первое включение / ручная правка конфига) заполняем дефолтом — обеим:
    // кривых две, для сети и батареи (комфорт в одних люксах у розетки и в дороге разный).
    private void SeedCurves()
    {
        if (_cfg.AutoBrightnessPointsAc.Count == 0)
            _cfg.AutoBrightnessPointsAc.AddRange(BrightnessCurve.DefaultPoints());
        if (_cfg.AutoBrightnessPointsBattery.Count == 0)
            _cfg.AutoBrightnessPointsBattery.AddRange(BrightnessCurve.DefaultPoints());
    }

    /// <summary>Есть ли датчик освещённости (для видимости фичи на вкладке «Экран»).</summary>
    public bool AlsAvailable => _als.Available;

    /// <summary>Текущая освещённость, лк (NaN — событий ещё не было) — живой индикатор в настройках.</summary>
    public float CurrentLux => _als.LastLux;

    /// <summary>Держать датчик для живого индикатора, пока жива аренда (XIC-84): при выключенной
    /// авто-яркости он иначе не стримит.</summary>
    public IDisposable WatchLux() => _als.Watch();

    /// <summary>«Инерция» датчика: окно медианы, сек (0 — мгновенные значения). Новые сэмплы
    /// подхватят окно сами — guard дёргать не нужно.</summary>
    public void SetBrightnessMedianSec(int seconds)
    {
        _cfg.AutoBrightnessMedianSec = Math.Clamp(seconds, 0, 600);
        _cfg.Save();
    }

    /// <summary>Сброс кривой обучения — только по явной кнопке (выкл/вкл фичи кривую не трогает).</summary>
    public void ResetBrightnessCurve() => _autoGuard.ResetCurve();

    /// <summary>Снимок кривой (сеть/батарея) для отрисовки графика на вкладке «Экран».</summary>
    public Config.BrightnessPoint[] BrightnessCurvePoints(bool online) => _autoGuard.CurveSnapshot(online);

    /// <summary>Кривая, правленная мышью на графике (XIC-33/XIC-66): сохранить и применить.</summary>
    public void SetBrightnessCurve(bool online, IReadOnlyList<Config.BrightnessPoint> points) =>
        _autoGuard.SetCurve(online, points);

    /// <summary>Лимиты яркости из окна настроек (сеть, батарея) — сохранить и свериться.</summary>
    public void SetBrightnessCaps(int ac, int batt)
    {
        _cfg.BrightnessCapAc = ac;
        _cfg.BrightnessCapBattery = batt;
        _cfg.Save();
        if (!_cfg.BrightnessCapEnabled) return;
        _capGuard.ResetBackoff(); // лимит сменили осознанно — старая пауза больше не про эти условия
        Task.Run(_capGuard.Evaluate);
    }

    // ---- Авто-герцовка ----

    /// <summary>Авто-герцовка: вкл — сразу применить частоту по текущему питанию, выкл — не трогаем.</summary>
    public void ToggleAutoHz(bool on)
    {
        _cfg.AutoRefreshRate = on;
        _cfg.Save();
        if (on) _hz.Reapply();
        AutoHzChanged?.Invoke(on);
    }

    /// <summary>
    /// Показ/скрытие «управления частотой» как фичи (меню/панель/вкладка «Экран»).
    /// Выключаем — активная авто-герцовка гасится (как <see cref="ToggleOwlFeature"/> гасит
    /// активный Awake): сначала возвращаем сеть-частоту, если «батарейная» успела примениться
    /// (иначе пользователь остался бы на 60 Гц без UI, чтобы это поправить), затем снимаем
    /// флаг — «взведённый» AutoRefreshRate без единой видимой поверхности врал бы читателям
    /// (OSD питания рисовал «• N Гц» при выключенной фиче), а повторное включение фичи
    /// молча возобновляло бы переключения.
    /// </summary>
    public void ToggleRefreshRateFeature(bool on)
    {
        _cfg.RefreshRateFeature = on;
        if (!on && _cfg.AutoRefreshRate)
        {
            int ac = _cfg.AcRefreshRate; // снять возможный батарейный троттлинг, не блокируя UI-поток
            Task.Run(() => Safe(() => RefreshRate.Apply(ac), false));
            _cfg.AutoRefreshRate = false;
        }
        else if (on && _cfg.AutoRefreshRate)
        {
            _hz.Reapply(); // флаг взведён только ручной правкой config.json — уважаем и применяем
        }
        _cfg.Save();
        RefreshRateFeatureChanged?.Invoke(); // перестроить панель/меню (ячейка герцовки уходит/появляется)
    }

    /// <summary>
    /// «Удерживать частоту»: возвращать заданную, если режим экрана сменили извне.
    /// Включение сразу подтягивает текущее состояние — экран мог уже уехать до того,
    /// как пользователь дошёл до тумблера.
    /// </summary>
    public void SetHoldRefreshRate(bool on)
    {
        _cfg.HoldRefreshRate = on;
        _cfg.Save();
        if (on) _hz.Reapply();
    }

    /// <summary>Частоты из окна настроек: сохранить и, если режим включён, применить сейчас.</summary>
    public void SetRefreshRates(int ac, int batt)
    {
        _cfg.AcRefreshRate = ac;
        _cfg.BatteryRefreshRate = batt;
        _cfg.Save();
        if (_cfg.AutoRefreshRate) _hz.Reapply();
    }

    /// <summary>
    /// Включить/исключить частоту из перебора по клавише (XIC-69). Храним ВЫБРАННЫЕ, а не
    /// исключённые: набор режимов зависит от панели, и на другом экране список «исключить»
    /// означал бы неизвестно что. Пустой список = «все» — ровно поведение до настройки.
    /// </summary>
    public void SetCycleRate(int hz, bool on)
    {
        var rates = _cfg.CycleRefreshRates ??= [.. RefreshRate.Supported()];
        if (on) { if (!rates.Contains(hz)) rates.Add(hz); }
        else rates.Remove(hz);
        rates.Sort();
        _cfg.Save();
    }

    // ---- «Сова», автозапуск, язык ----

    /// <summary>Показ/скрытие «режима совы» как фичи; при скрытии активный режим гасится.</summary>
    public void ToggleOwlFeature(bool on)
    {
        _cfg.OwlMode = on;
        if (!on && _cfg.Awake) { AwakeMode.Disable(_cfg); _cfg.Awake = false; }
        _cfg.Save();
        OwlFeatureChanged?.Invoke(); // перестроить раскладку панели (сова появляется/уходит)
    }

    /// <summary>«Режим совы»: включить/выключить «не спать».</summary>
    public void ToggleAwake()
    {
        if (_cfg.Awake) { AwakeMode.Disable(_cfg); _cfg.Awake = false; }
        else if (AwakeMode.Enable(_cfg)) { _cfg.Awake = true; }
        _cfg.Save();
        AwakeChanged?.Invoke();
    }

    /// <summary>Автозапуск. schtasks может блокировать до 10 с (WaitForExit) — не с UI-потока.</summary>
    public void ToggleAutoStart(bool on)
    {
        Task.Run(() =>
        {
            Safe(() => { AutoStart.Set(on); return true; }, false);
            _autoStart = Safe(AutoStart.IsEnabled, on);  // перечитать реальное состояние
            _cfg.AutoStart = _autoStart;
            _cfg.Save();
        });
    }

    /// <summary>Ярлык в меню «Пуск» есть (XIC-106). Без кэша: проверка — один File.Exists, а
    /// удалить ярлык могут и руками.</summary>
    public static bool StartMenuEnabled => StartMenuShortcut.Exists();

    /// <summary>Ярлык в «Пуск»: создать на текущий exe или убрать. Файл и COM — миллисекунды,
    /// воркер не нужен. Возвращает итоговое состояние.</summary>
    public static bool ToggleStartMenu(bool on)
    {
        StartMenuShortcut.Set(on);
        return StartMenuEnabled;
    }

    /// <summary>Доступные языки (культура + родное название) — для комбо настроек.</summary>
    public IReadOnlyList<LangInfo> Languages => _loc.Available;

    /// <summary>Текущий язык интерфейса (культурный код).</summary>
    public string CurrentLanguage => _loc.Current;

    /// <summary>Тема флайаутов (панель/OSD/«Монитор»): null — тёмная, "light", "system".
    /// Применяется сразу; TrayApp перерисует видимые окна по колбэку.</summary>
    public void SetFlyoutTheme(string? theme)
    {
        _cfg.FlyoutTheme = theme;
        _cfg.Save();
        FlyoutPalette.Apply(theme);
        FlyoutThemeChanged?.Invoke();
    }

    /// <summary>Смена языка (культурный код): применяется сразу; UI сам пересоберёт свои подписи.</summary>
    public void SetLanguage(string culture)
    {
        _loc.Current = culture;        // Loc нормализует неизвестную культуру к базовой
        _cfg.Language = _loc.Current;
        _cfg.Save();
        LanguageChanged?.Invoke();
    }

    // ---- Тачпад / сенсорный экран ----

    /// <summary>Тачпад вкл/выкл: CM-вызовы небыстрые (сотни мс) — в фоне; колбэк придёт с фона.</summary>
    public void ToggleTouchpad() => Task.Run(() =>
    {
        bool? on = Safe<bool?>(() => _touchpad.Toggle(), null);
        if (on is bool b) TouchpadToggled?.Invoke(b);
    });

    /// <summary>Сенсорный экран вкл/выкл — то же самое, но для дигитайзера экрана.</summary>
    public void ToggleTouchscreen() => Task.Run(() =>
    {
        bool? on = Safe<bool?>(() => _touchscreen.Toggle(), null);
        if (on is bool b) TouchscreenToggled?.Invoke(b);
    });

    // ---- Проверка обновлений (XIC-20) ----

    /// <summary>Последний найденный релиз (не обязательно новее нас — см. <see cref="LastUpdateCheck"/>).
    /// Держим на всю сессию: окно настроек пересобирается на каждый показ (и на смену темы/DPI/языка),
    /// запрос оттуда улетал бы по нескольку раз.</summary>
    public ReleaseInfo? Update { get; private set; }

    /// <summary>Чем закончилась последняя проверка — «О программе» отвечает пользователю,
    /// нажавшему «Проверить обновления», а не молчит.</summary>
    public UpdateStatus LastUpdateCheck { get; private set; } = UpdateStatus.NotChecked;

    /// <summary>Новая версия найдена — TrayApp решает, показывать ли тост.</summary>
    public Action<ReleaseInfo>? UpdateFound;

    /// <summary>
    /// Проверить выход новой версии. Тумблер выключен — не ходим в сеть вообще (он и есть
    /// выключатель трафика). Обычная проверка — не чаще раза в сутки; force (кнопка «Проверить
    /// сейчас») это окно игнорирует, потому что это явное действие пользователя.
    /// </summary>
    public async Task CheckUpdatesAsync(bool force)
    {
        if (!force && !UpdateCheck.DueForCheck(_cfg.CheckUpdates, _cfg.LastUpdateCheckUtc, DateTime.UtcNow)) return;
        if (force && !_cfg.CheckUpdates) return; // выключено — молчим даже по кнопке

        _cfg.LastUpdateCheckUtc = DateTime.UtcNow;
        _cfg.Save();

        var release = await UpdateCheck.FetchLatestAsync().ConfigureAwait(false);
        if (release is null)
        {
            LastUpdateCheck = UpdateStatus.Failed; // нет сети/таймаут/лимит — так и скажем
            return;
        }

        var current = UpdateCheck.CurrentVersion();
        // дев-сборку не называем «последней версией»: релиз на GitHub заведомо свежее её 0.0.0
        LastUpdateCheck = UpdateCheck.IsDevBuild(current) ? UpdateStatus.DevBuild
            : UpdateCheck.IsNewer(release.Version, current) ? UpdateStatus.Available
            : UpdateStatus.UpToDate;
        // отметку на «О программе» держим, только если релиз реально новее: иначе на свежей
        // установке вкладка писала бы «доступна X», когда X и так стоит
        Update = release; // что именно показать — решает статус выше, а не сам факт находки

        // тост — раз на версию; отметка на «О программе» при этом остаётся
        if (UpdateCheck.ShouldNotify(release.Version, current, _cfg.SkippedVersion))
            UpdateFound?.Invoke(release);
    }

    /// <summary>Тумблер «Проверять обновления». Включили — сразу проверяем, иначе пришлось бы
    /// ждать следующего запуска.</summary>
    public void SetCheckUpdates(bool on)
    {
        _cfg.CheckUpdates = on;
        _cfg.Save();
        if (on) _ = Task.Run(() => CheckUpdatesAsync(force: true));
    }

    // ---- Драйверы и BIOS у OEM (XIC-95) ----

    /// <summary>Последняя проверка драйверов — на всю сессию, как и <see cref="Update"/>: вкладка
    /// пересобирается на каждый показ, а в сеть ходим только по кнопке.</summary>
    public DriverCheckResult DriverCheck { get; private set; } = DriverCheckResult.None;

    private int _driverCheckRunning;

    /// <summary>Проверить у Xiaomi (только по явному нажатию). Повторное нажатие во время
    /// проверки ничего не делает. Звать из фонового потока.</summary>
    public async Task CheckDriversAsync()
    {
        if (Interlocked.Exchange(ref _driverCheckRunning, 1) == 1) return;
        var previous = DriverCheck;
        DriverCheck = previous with { Status = DriverCheckStatus.Running };
        // Task.Run: синхронная часть проверки (WMI-перечень драйверов) длится секунды — вызывающий
        // должен сразу получить задачу и успеть показать «Проверяю…»
        try { DriverCheck = await Task.Run(() => OemDriverCheck.RunAsync(CurrentFirmware)).ConfigureAwait(false); }
        catch (Exception ex)
        {
            Log.Ex("CheckDrivers", ex);
            DriverCheck = previous with { Status = DriverCheckStatus.Failed, CheckedAt = DateTime.Now };
        }
        finally { Volatile.Write(ref _driverCheckRunning, 0); }
    }

    // Текущие версии прошивок (XIC-104): тачпад — контроллер касаний через COL04 и MCU силы через
    // COL05 (в тестах _haptics нет), экран — ROM Ver контроллера панели через IGCL
    private string? CurrentFirmware(string module) => module switch
    {
        OemProtocol.TouchpadFirmware when _haptics is { } h => DriverMatch.TouchpadCurrent(h.ReadControllerVersion(), h.ReadFirmwareVersion()),
        OemProtocol.PanelFirmware => PanelFirmware.ReadRomVersion(),
        _ => null,
    };

    // ---- Службы Xiaomi: MiDeviceService и MiService (XIC-87) ----

    // Одна операция за раз на обе службы: остановка ждёт до ~15 с, параллельно им незачем
    private readonly object _oemServiceLock = new();
    private (string Name, bool On)? _oemServiceOp;
    private (string Name, OemServiceResult Error)? _oemServiceError;

    /// <summary>Состояние службы <paramref name="name"/> для вкладки: SCM сейчас, идёт ли по ней
    /// операция (null — нет, false — отключаем, true — включаем) и ошибка её последнего нажатия.</summary>
    public OemServiceView GetOemServiceView(string name)
    {
        lock (_oemServiceLock)
            return new(OemService.Read(name),
                _oemServiceOp is { } op && op.Name == name ? op.On : null,
                _oemServiceError is { } e && e.Name == name ? e.Error : null);
    }

    /// <summary>
    /// Отключить (<paramref name="on"/> = false) или включить службу — только по кнопке. Тип
    /// запуска до отключения запоминается здесь, в UI-потоке (конфиг пишем не из пула); сама
    /// остановка/запуск ждёт службу до ~15 с — на пуле. Нажатие во время другой операции
    /// ничего не делает.
    /// </summary>
    public Task SetOemServiceAsync(string name, bool on)
    {
        lock (_oemServiceLock)
        {
            if (_oemServiceOp is not null) return Task.CompletedTask;
            _oemServiceOp = (name, on);
        }
        _cfg.OemServiceStartTypes ??= new(StringComparer.OrdinalIgnoreCase);
        if (!on && OemService.Read(name).StartType is var current && OemService.ShouldRemember(current))
        {
            _cfg.OemServiceStartTypes[name] = current.ToString();
            _cfg.Save();
        }
        var restore = OemService.RestoreTarget(_cfg.OemServiceStartTypes.GetValueOrDefault(name));
        return Task.Run(() =>
        {
            var r = OemServiceResult.Failed;
            try { r = on ? OemService.Enable(name, restore) : OemService.Disable(name); }
            finally
            {
                lock (_oemServiceLock)
                {
                    _oemServiceOp = null;
                    _oemServiceError = r == OemServiceResult.Ok ? null : (name, r);
                }
            }
        });
    }

    /// <summary>
    /// Мёртвая зона у нижнего края тачпада вкл/выкл. Реестр правим только отсюда — то есть
    /// только по явному переключению пользователем; перезапуск узла тачпада (сотни мс, панель
    /// на секунду пропадает) — в фоне, чтобы не морозить окно настроек.
    /// </summary>
    public void SetTouchpadDeadZone(bool on)
    {
        _cfg.TouchpadDeadZone = on;
        _cfg.Save();
        Task.Run(() => Safe(_deadZone.Apply, false));
    }

    /// <summary>Высота мёртвой зоны (мм). Применяем сразу, но только если зона включена —
    /// иначе выбор высоты «про запас» молча включил бы её.</summary>
    public void SetTouchpadDeadZoneMm(int mm)
    {
        _cfg.TouchpadDeadZoneMm = mm;
        _cfg.Save();
        if (_cfg.TouchpadDeadZone) Task.Run(() => Safe(_deadZone.Apply, false));
    }

    /// <summary>
    /// Краевые ползунки тачпада вкл/выкл (XIC-61). Как и мёртвая зона, трогает реестр только
    /// по явному переключению; перезапуск узла и подъём чтения касаний — в фоне, окно настроек
    /// не морозим.
    /// </summary>
    public void SetTouchpadEdgeSliders(bool on)
    {
        _cfg.TouchpadEdgeSliders = on;
        _cfg.Save();
        Task.Run(() => Safe(_edges.Apply, false));
    }

    /// <summary>Ширина краевых полос (мм). Применяем сразу, но только при включённой фиче —
    /// иначе выбор «про запас» молча включил бы её.</summary>
    public void SetTouchpadEdgeWidthMm(int mm)
    {
        _cfg.TouchpadEdgeWidthMm = mm;
        _cfg.Save();
        if (_cfg.TouchpadEdgeSliders) Task.Run(() => Safe(_edges.Apply, false));
    }

    /// <summary>Чувствительность краевых ползунков (проходов на всю шкалу). Реестра не касается —
    /// пересобираем только пересчёт шагов, поэтому ни перезапуска узла, ни перечитывания зон.</summary>
    public void SetTouchpadEdgeSwipes(int swipes)
    {
        _cfg.TouchpadEdgeSwipesPerRange = swipes;
        _cfg.Save();
        Safe(() => { _edges.Reconfigure(); return true; }, false);
    }

    /// <summary>Поменять края местами. Реестра не касается — меняется только трактовка жеста,
    /// поэтому ни перезапуска узла, ни перечитывания зон не нужно.</summary>
    public void SetTouchpadEdgeSwap(bool on)
    {
        _cfg.TouchpadEdgeSwap = on;
        _cfg.Save();
    }

    /// <summary>Щелчок мотора на шаге краевого ползунка (XIC-73). Ползунки читают флаг на
    /// каждом шаге, так что ни перезапуска узла, ни пересборки жеста не нужно.</summary>
    public void SetTouchpadEdgeHaptics(bool on)
    {
        _cfg.TouchpadEdgeHaptics = on;
        _cfg.Save();
    }

    /// <summary>Действие на сильное нажатие тачпада (XIC-78). Смена одного действия на другое —
    /// только конфиг; включение/выключение фичи ещё и переключает второй щелчок прошивки (0x59)
    /// и подписку на касания — в фоне, запись в тачпад ~0,5 с.</summary>
    public void SetTouchpadHeavyPress(string action)
    {
        bool was = _heavy?.Enabled ?? false;
        _cfg.TouchpadHeavyPressAction = action;
        _cfg.Save();
        if (_heavy is not { } heavy) return;
        if (heavy.Enabled != was) Task.Run(() => Safe(() => { heavy.Apply(); return true; }, false));
        else heavy.SyncMouse(); // клик мышью ↔ прочее действие: хук мыши только под клики (XIC-108)
    }

    /// <summary>Команда для действия «Запустить программу» на сильном нажатии.</summary>
    public void SetTouchpadHeavyPressCommand(string? command)
    {
        _cfg.TouchpadHeavyPressCommand = command;
        _cfg.Save();
    }

    /// <summary>Минимальный промежуток между щелчками краевых ползунков, мс. Ползунки читают
    /// его на каждом шаге — применяется сразу.</summary>
    public void SetTouchpadEdgeHapticsMs(int ms)
    {
        _cfg.TouchpadEdgeHapticsMs = ms;
        _cfg.Save();
    }

    /// <summary>Сила щелчка краевых ползунков (XIC-73). Живёт в самом тачпаде, как и прочие
    /// тактильные настройки, — запись с проверкой чтением, в фоне.</summary>
    public void SetTouchpadSlideStrength(int strength) =>
        WriteHaptics(h => h.SetSlide(strength), s => s with { Slide = strength });

    /// <summary>Сила вибрации и порог нажатия, прочитанные из тачпада на старте (XIC-77).
    /// null — тачпада с вендорским каналом нет (другая модель) или он не ответил: вкладка
    /// тогда раздел не показывает.</summary>
    public TouchpadHapticsState? TouchpadHaptics { get; private set; }

    /// <summary>Сила вибрации тачпада. Пишется в сам тачпад (переживает сон и перезагрузку,
    /// поэтому в конфиг не попадает); запись с проверкой чтением — в фоне, ~0,5 с.</summary>
    public void SetTouchpadVibration(HapticsVibration level) =>
        WriteHaptics(h => h.SetVibration(level), s => s with { Vibration = level });

    /// <summary>Порог нажатия тачпада в единицах прошивки (ступени — PressurePresets).</summary>
    public void SetTouchpadPressure(int threshold) =>
        WriteHaptics(h => h.SetPressure(threshold), s => s with { Pressure = threshold });

    private void WriteHaptics(Func<TouchpadHaptics, bool> write, Func<TouchpadHapticsState, TouchpadHapticsState> update)
    {
        if (_haptics is not { } haptics) return;
        Task.Run(() =>
        {
            if (Safe(() => write(haptics), false))
            {
                if (TouchpadHaptics is { } s) TouchpadHaptics = update(s);
            }
            else FirmwareFailed?.Invoke(); // тачпад не подтвердил — честная ошибка, кэш не трогаем
        });
    }

    /// <summary>Тачпад в системе есть — иначе опция в настройках бессмысленна.</summary>
    public bool TouchpadEdgesAvailable => Safe(() => _edges.Available, false);

    private static T Safe<T>(Func<T> f, T fallback,
        [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        try { return f(); }
        catch (Exception ex) { Log.Ex($"AppController.{caller}", ex); return fallback; }
    }
}
