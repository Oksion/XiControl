using Microsoft.Win32;
using XiControl.Config;
using XiControl.Input;
using XiControl.Localization;
using XiControl.SystemIntegration;
using XiControl.Wmi;
using NativePowerStatus = XiControl.SystemIntegration.PowerStatus;

namespace XiControl.Ui;

/// <summary>Иконка в трее + всплывающее меню: заряд, режимы, язык, выход.</summary>
public sealed class TrayApp : IDisposable
{
    private readonly NotifyIcon _tray;
    private readonly TrayMenuBuilder _menu;
    private readonly IMifsClient _mifs;
    private readonly AppConfig _cfg;
    private readonly OsdForm _osd = new();
    private readonly LevelFlyout _level = new(); // яркость с края тачпада — как системное окно (XIC-97)
    private readonly IKeyEventSource _events;
    private readonly IPowerEvents _power;
    private readonly QuickPanelForm _panel;
    private bool _lastOnline;  // прошлое состояние питания (для OSD только на реальном переходе)
    private bool _locked;      // сессия заблокирована (Win+L): OSD не виден — обратная связь звуком/тостом (XIC-11)
    // Действие по клику на тост. Ставится при КАЖДОМ показе (у большинства — null): иначе клик по
    // следующему, постороннему тосту исполнил бы чужое — с XIC-106 это создание ярлыка без спроса
    private Action? _balloonClick;

    // Кэш отчёта о батарее (BatteryTab + /status API): износ/циклы/ёмкость меняются раз в
    // сутки-недели, а окно настроек пересобирается на каждый Popup/смену языка — держим короткий
    // TTL, чтобы не дёргать WMI+MIFS повторно. Lock: к кэшу ходит и поток API-запросов.
    private const long BatteryReportTtlMs = 60_000;
    private readonly object _apiLock = new();
    private (SystemIntegration.BatteryReport report, long at)? _batteryCache;

    // HTTP API (XIC-13): хост живёт только пока фича включена; PowerDraw — свой (ленивый),
    // чтобы не делить хэндл батареи с «Монитором» между потоками
    private readonly ApiSettings _api;
    private HttpApi? _apiHost;
    private PowerDraw? _apiDraw;

    // командный слой: все Set*/Toggle* и стартовая логика — в AppController
    private readonly AppController _controller;

    // политика обновления значка (опрос/кэш/тема) — вынесена в TrayIconController
    private readonly TrayIconController _icon;

    // Индикатор-метрика в трее (XIC-35): существует только при включённой опции —
    // выключено значит не создан вовсе (ни значка, ни таймера, ни источников)
    private TrayMetricIcon? _metric;

    // «В дорогу»: наблюдение за 100% вынесено в TravelChargeMonitor
    private readonly TravelChargeMonitor _travel;

    // «Заряд дошёл до порога» — источник события для вебхука (XIC-75)
    private readonly ChargeLimitWatcher _chargeLimit;

    // Жесты Mi-кнопки и роутинг клавиш — вынесены в Input/ (MiButtonGesture, KeyRouter)
    private readonly MiButtonGesture _mi;
    private readonly KeyRouter _router;
    private readonly CopilotKeyHook _copilotKey = new(); // хук только при назначенном действии (XIC-89)

    /// <summary>Режим, о котором мы уже сообщили пользователю. Прошивка шлёт уведомление
    /// 0x16 на любую смену — включая нашу собственную и по два раза на одно переключение;
    /// это поле отличает «новость» от эха. Никогда не источник правды о текущем режиме:
    /// его спрашивают у прошивки (см. TrayText, ApiStatusSnapshot).</summary>
    private PerfMode? _shownMode;

    /// <summary>Выбранный человеком режим — отдельно от того, что объявила прошивка: на части
    /// моделей она сама меняет режим на смене питания, и его надо вернуть (XIC-110).</summary>
    private readonly ModeHold _hold = new();

    // Конструктор только сохраняет зависимости и монтирует UI-каркас (меню, значок,
    // панель, подписки, колбэки контроллера). Стартовая бизнес-логика — в Start().
    public TrayApp(IMifsClient mifs, AppConfig cfg, IKeyEventSource events, IPowerEvents power,
        PowerProfileGuard powerGuard, TouchpadControl touchpad, TouchscreenControl touchscreen,
        TravelChargeMonitor travel, TrayIconController icon, AppController controller, ApiSettings api,
        ChargeLimitWatcher chargeLimit)
    {
        _mifs = mifs;
        _cfg = cfg;
        _events = events;
        _power = power;
        _travel = travel;
        _chargeLimit = chargeLimit;
        _icon = icon;
        _controller = controller;
        _api = api;

        // меню трея: построение/тема/показ — в TrayMenuBuilder, окна и выход — наши колбэки
        _menu = new TrayMenuBuilder(cfg, mifs, controller)
        {
            ShowMonitor = ShowMonitor,
            OpenSettings = OpenSettings,
            ExitRequested = () => { _tray!.Visible = false; Application.Exit(); },
            MonitorVisible = () => _monitor?.Visible == true,
        };

        _tray = new NotifyIcon
        {
            Icon = TrayIcons.ForMode(null, Theme.TaskbarIsLight()),
            Visible = true,
            Text = Loc.T("app.name"),
            ContextMenuStrip = _menu.Menu,
        };
        // контроллер решает «когда перерисовать», мы — «как» (рендер + NotifyIcon)
        _icon.Apply = (mode, light) => Safe(() => { _tray.Icon = TrayIcons.ForMode(mode, light); return true; }, false);
        // живой тултип (имя • режим • заряд) — обновляется на каждом опросе значка
        _icon.Polled = mode => Safe(() => { _tray.Text = TrayText(mode); return true; }, false);
        // Левый клик — быстрая панель (богатый UI не прячем за аппаратной кнопкой); правый — меню
        _tray.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) _panel!.Toggle(); };

        // Профили питания: после применения режима обновить значок трея
        powerGuard.ModeApplied = () =>
        {
            _controller.SyncPowerMode(); // и режим питания Windows (XIC-96) — сверка сама уходит на пул
            if (_osd.IsHandleCreated) _osd.BeginInvoke(new Action(() => _icon.Refresh()));
        };

        // Дозарядились до 100% «в дорогу» → OSD + джингл (сам опрос — в мониторе)
        _travel.Ready = () =>
        {
            _osd.Flash(OsdKind.Travel, Loc.T("osd.travel.ready"));
            if (_cfg.TravelSound) Sound.PlayTravelReady(_cfg.TravelSoundFile);
        };

        // Заряд дошёл до порога. Два независимых потребителя одного события:
        // человек (XIC-74 — только программный порог: аппаратный прошивка отработает сама)
        // и чужая система (XIC-75 — вебхук, если настроен).
        _chargeLimit.Reached = (pct, target, reminder) =>
        {
            if (target.Soft)
            {
                // пишем в лог и само предупреждение, не только вебхук: «а мне ничего не
                // показало» — типовая жалоба, и без отметки её нечем разбирать
                Log.Write($"SoftCharge: {pct}% ≥ {target.Limit}% — {(reminder ? "напоминание" : "предупреждение")}");
                _osd.Flash(OsdKind.CareOn, Loc.T("osd.softcharge", pct),
                    Loc.T(reminder ? "osd.softcharge.again" : "osd.softcharge.sub"));
                if (_cfg.SoftChargeAlertSound) Sound.PlayTravelReady(_cfg.TravelSoundFile);
                // Плюс системный тост — ОДИН раз, вместе с первым предупреждением: OSD живёт
                // пару секунд и на заблокированном экране не виден вовсе (secure desktop),
                // а тост висит десять и переживает полноэкранное окно поверх нашего.
                //
                // В центре уведомлений он НЕ остаётся (проверено): balloon tip от NotifyIcon
                // Windows 11 рисует как тост, но в историю кладёт только приложения с
                // зарегистрированным AppUserModelID — а он требует ярлыка в «Пуске», то есть
                // следа в системе, которого у портативного exe быть не должно.
                // Напоминания тостами не дублируем: три штуки подряд — уже спам.
                if (!reminder) Safe(() => { Balloon(10_000, Loc.T("app.name"),
                    $"{Loc.T("osd.softcharge", pct)} — {Loc.T("osd.softcharge.sub")}",
                    ToolTipIcon.Warning); return true; }, false);
            }
            // напоминание — только человеку: розетке второй раз то же событие не нужно,
            // она либо сработала, либо её там нет
            if (reminder || !_api.WebhookOnChargeLimit || !Webhook.IsAllowed(_api.WebhookUrl)) return;
            string url = _api.WebhookUrl!;
            string json = Webhook.Payload("chargeLimit", target.Limit, ApiStatusSnapshot(), hardwareLimit: !target.Soft);
            Log.Write($"ChargeLimit: {pct}% ≥ {target.Limit}% — шлём вебхук");
            _ = Task.Run(() => Webhook.SendAsync(url, json));
        };

        // OSD на смену питания. Подписка через IPowerEvents (не SystemEvents напрямую):
        // прод-реализация маршалит Resume/StatusChange в UI-поток — иначе Rearm «в дорогу»
        // стартовал бы таймер с фонового потока SystemEvents, где тот не тикает
        _ = _osd.Handle; // форсируем создание хэндла для маршалинга событий в UI-поток
        _lastOnline = PowerLine.IsOnline();
        _power.PowerModeChanged += OnPower;
        SystemEvents.SessionSwitch += OnSessionSwitch; // блокировка/разблокировка — для «слепой» обратной связи

        // Панель по Mi-кнопке + слушатель клавиш прошивки. Панель — чистый view:
        // команды идут в контроллер, обратная связь — его колбэками ниже.
        _panel = new QuickPanelForm(_mifs, _cfg, touchpad, touchscreen);
        _panel.MonitorRequested = ShowMonitor;
        _panel.SettingsRequested = OpenSettings;
        _panel.SetMode = _controller.SetMode;
        _panel.SetCare = _controller.ToggleCare;
        _panel.SetTravel = _controller.SetTravel;
        _panel.ToggleOwl = _controller.ToggleAwake;
        _panel.SetAutoHz = _controller.ToggleAutoHz;
        _panel.ToggleTouchpad = _controller.ToggleTouchpad;
        _panel.ToggleTouchscreen = _controller.ToggleTouchscreen;
        _panel.SyncCare = () => _controller.SyncCareFromFirmware();

        // Уведомления контроллера → обратная связь UI: панель открыта — обновляется она,
        // иначе OSD; значок обновляем после смены режима. Сама логика — в AppController.
        _controller.CareChanged = on =>
        {
            _chargeLimit.Rearm(); // порог включили/выключили/сменили — пересмотреть наблюдение
            if (_panel.Visible) _panel.RefreshUi();
            else _osd.Flash(on ? OsdKind.CareOn : OsdKind.CareOff,
                            on ? Loc.T("osd.care.on") : Loc.T("osd.care.off"));
        };
        _controller.TravelChanged = on =>
        {
            // «В дорогу» снимает порог — наблюдение за ним встаёт, по выходу взводится снова (XIC-99)
            _chargeLimit.Rearm();
            // экран заблокирован: OSD под локскрином не виден (secure desktop) — «слепая» обратная
            // связь: различимый джингл вкл/выкл + toast (Windows сама показывает его на локскрине).
            // В обычном режиме — как раньше, без звука и тостов (XIC-11)
            if (_locked)
            {
                if (_cfg.TravelLockSound) Sound.PlayToggle(on);
                if (_cfg.TravelLockToast) Safe(() => { Balloon(4000, Loc.T("app.name"),
                    on ? $"{Loc.T("osd.travel")} — {Loc.T("osd.travel.sub", _cfg.TravelPercent())}" : Loc.T("osd.travel.off"),
                    ToolTipIcon.Info); return true; }, false);
                return;
            }
            if (_panel.Visible) _panel.RefreshUi();
            else if (on) _osd.Flash(OsdKind.Travel, Loc.T("osd.travel"), Loc.T("osd.travel.sub", _cfg.TravelPercent()));
            else _osd.Flash(OsdKind.TravelOff, Loc.T("osd.travel.off"));
        };
        _controller.TravelCancelled = () =>
        {
            _chargeLimit.Rearm(); // зарядку выдернули — на батарее и так стоит, но правило одно (XIC-99)
            if (_panel.Visible) _panel.RefreshUi();
        };
        _controller.ModeSet = m =>
        {
            _hold.Choose(m);
            _shownMode = m;                        // прошивка сейчас пришлёт эхо 0x16 — гасим его
            if (_panel.Visible) _panel.RefreshUi(); // выбор сделан в панели — OSD поверх не нужен
            else _osd.Flash(ModeUi.Kind(m), Loc.T(ModeUi.Key(m) ?? "mode.auto"));
            _icon.Refresh();
        };
        _controller.ModeCycled = m =>
        {
            _hold.Choose(m);
            _shownMode = m;
            if (_panel.Visible) _panel.RefreshUi(); // выбор «перелистывается» в панели, OSD не нужен
            else _osd.Flash(ModeUi.Kind(m), Loc.T(ModeUi.Key(m) ?? "mode.auto"));
            _icon.Refresh();
        };
        _controller.ProfileModeApplied = () => _icon.Refresh();
        _controller.ModesReloaded = _panel.ReloadModes;
        _controller.AutoHzChanged = on =>
        {
            if (_panel.Visible) _panel.RefreshUi();
            else if (on) _osd.Flash(OsdKind.RefreshRate, Loc.T("osd.hz.on"),
                                    Loc.T("osd.hz.on.sub", _cfg.AcRefreshRate, _cfg.BatteryRefreshRate));
            else _osd.Flash(OsdKind.RefreshRateOff, Loc.T("osd.hz.off"));
        };
        // Авто-яркость приходит и от клавиши, и от тумблера в настройках — OSD в обоих случаях,
        // как у авто-герцовки: подтверждение нужно ровно тогда, когда панель его не показывает.
        _controller.AutoBrightnessChanged = on =>
        {
            if (_panel.Visible) _panel.RefreshUi();
            else _osd.Flash(on ? OsdKind.AutoBrightOn : OsdKind.AutoBrightOff,
                            Loc.T(on ? "osd.autobright.on" : "osd.autobright.off"));
        };
        _controller.RefreshRateFeatureChanged = _panel.ReloadModes; // ячейка герцовки появляется/уходит
        _controller.OwlFeatureChanged = _panel.ReloadModes; // сова появляется/уходит из раскладки
        _controller.AwakeChanged = () => { if (_panel.Visible) _panel.RefreshUi(); };
        _controller.LanguageChanged = () => _icon.Refresh(); // Polled обновит тултип на новом языке
        _controller.FlyoutThemeChanged = RepaintFlyouts;     // палитру уже пересчитал контроллер
        // честная обратная связь: команда прошивке не прошла — говорим прямо, а не «успех»
        // BeginInvoke: запись в тачпад (XIC-77) сообщает об отказе с фонового потока
        _controller.FirmwareFailed = () => _osd.BeginInvoke(new Action(() =>
            _osd.Flash(OsdKind.Error, Loc.T("osd.failed"), Loc.T("osd.failed.sub"))));
        _controller.UpdateFound = OnUpdateFound;
        _tray.BalloonTipClicked += (_, _) =>
        {
            var click = _balloonClick;
            _balloonClick = null;
            click?.Invoke();
        };
        // тачпад/экран: колбэк приходит с фонового потока — маршалим в UI
        _controller.TouchpadToggled = b => _osd.BeginInvoke(new Action(() =>
        {
            if (_panel.Visible) _panel.RefreshUi();
            else _osd.Flash(b ? OsdKind.TouchpadOn : OsdKind.TouchpadOff,
                            Loc.T(b ? "osd.touchpad.on" : "osd.touchpad.off"));
        }));
        _controller.TouchscreenToggled = b => _osd.BeginInvoke(new Action(() =>
        {
            if (_panel.Visible) _panel.RefreshUi();
            else _osd.Flash(b ? OsdKind.TouchscreenOn : OsdKind.TouchscreenOff,
                            Loc.T(b ? "osd.touchscreen.on" : "osd.touchscreen.off"));
        }));
        // Все три жеста Mi настраиваются (MiClickAction/MiDoubleAction/MiHoldAction); "none"
        // гасит жест: двойной — одинарный срабатывает мгновенно, удержание — уходит в клик
        _mi = new MiButtonGesture(holdMs: _cfg.MiHoldMs, doubleClickMs: _cfg.MiDoubleClickMs)
        {
            Click = () => _router!.Run(_cfg.MiClickAction, _cfg.MiClickCommand),
            DoubleClick = () => _router!.Run(_cfg.MiDoubleAction, _cfg.MiDoubleCommand),
            Hold = () => _router!.Run(_cfg.MiHoldAction, _cfg.MiHoldCommand),
            DoubleEnabled = () => !IsNone(_cfg.MiDoubleAction),
            HoldEnabled = () => !IsNone(_cfg.MiHoldAction),
        };
        // Роутинг клавиш: исполнители действий — командный слой (окна/панель — наши)
        _router = new KeyRouter(_cfg, _mi)
        {
            CycleModes = _controller.CycleMode,
            ToggleCharge = _controller.ToggleCharge,
            TogglePanel = _panel.Toggle,
            ToggleOwl = _controller.ToggleAwake,
            ToggleMonitor = ToggleMonitor,
            ToggleTravel = () => _controller.SetTravel(!_cfg.TravelMode),
            ToggleTouchpad = _controller.ToggleTouchpad,
            ToggleTouchscreen = _controller.ToggleTouchscreen,
            ToggleAutoBrightness = () => _controller.SetAutoBrightness(!_cfg.AutoBrightness),
            AutoBrightnessAvailable = () => _controller.AlsAvailable,
            CycleRefreshRate = () => _ = CycleRefreshRateAsync(),
            Projection = KeyActions.Projection,
            Screenshot = KeyActions.Screenshot,
            TaskView = KeyActions.TaskView,
            OpenSettings = KeyActions.OpenSettings,
            Copilot = KeyActions.Copilot,
            MediaPlayPause = KeyActions.MediaPlayPause,
            MediaNext = KeyActions.MediaNext,
            MediaPrev = KeyActions.MediaPrev,
            MediaStop = KeyActions.MediaStop,
            Calculator = KeyActions.Calculator,
            ScreenOff = KeyActions.ScreenOff,
            Launch = KeyActions.LaunchCommand,
            MicKey = OnMicKey,
            BacklightKey = OnBacklightKey,
            ProjectionWarningKey = OnProjectionWarningKey,
            TouchpadStateKey = value => ShowToggleOsd(
                value != 0 ? OsdKind.TouchpadOn : OsdKind.TouchpadOff,
                value != 0 ? "osd.touchpad.on" : "osd.touchpad.off"),
            LowPowerKey = _ => WeakChargerOsd(),
            NumLockKey = value => ShowLockOsd(LockOsd.NumLock,
                value != 0 ? OsdKind.NumLockOn : OsdKind.NumLockOff,
                "osd.numlock", value != 0),
            RefreshRateKey = OnRefreshRateKey,
            WinKeyLockKey = value => ShowLockOsd(LockOsd.WinKeyLock,
                value != 0 ? OsdKind.WinKeyLockOn : OsdKind.WinKeyLockOff,
                value != 0 ? "osd.winkey.locked" : "osd.winkey.unlocked"),
            CameraPrivacyKey = value => Log.Write($"Key: camera/privacy 0xA0 value=0x{value:X2}"),
            FnLockKey = OnFnLockKey,
            CapsLockKey = value => ShowLockOsd(LockOsd.CapsLock,
                value != 0 ? OsdKind.CapsLockOn : OsdKind.CapsLockOff,
                "osd.capslock", value != 0),
            PerformanceKey = OnPerformanceKey,
            PanelVisible = () => _panel.Visible,
        };
        _events.KeyPressed += OnKey;
        // Сильное нажатие на тачпад (XIC-78) — назначаемое действие по тем же правилам, что у
        // клавиш, и тем же путём: из потока касаний в UI-поток, там — роутер
        _controller.TouchpadHeavyPressed = () => _panel.BeginInvoke(() =>
            _router.Run(_cfg.TouchpadHeavyPressAction, _cfg.TouchpadHeavyPressCommand));
        // Клавиша Copilot (XIC-89) — тот же путь: с потока хука в UI-поток, там — роутер
        _copilotKey.Pressed += () => _panel.BeginInvoke(() =>
            _router.Run(_cfg.CopilotKeyAction, _cfg.CopilotKeyCommand));
        _copilotKey.Sync(_cfg.CopilotKeyAction);
        // Яркость с края тачпада (XIC-97): шаги идут пачками раз в 50 мс, плашка обновляется на месте
        _controller.EdgeLevelChanged = (kind, level) => _panel.BeginInvoke(() => _level.ShowLevel(kind, level));
        _controller.LevelChangedElsewhere = (kind, level) => _panel.BeginInvoke(() => _level.Elsewhere(kind, level));

        // Реакция на смену темы Windows
        SystemEvents.UserPreferenceChanged += OnUserPref;
    }

    /// <summary>
    /// Старт приложения: бизнес-логика — в контроллере, здесь только запуск слушателей
    /// и прогрев UI. Порядок — как до Application.Run.
    /// </summary>
    public void Start()
    {
        OsdApplied(); // длительность и позиция — до первых OSD

        _controller.Startup();

        // режим после старта (восстановленный, закреплённый или какой был) — отправная точка
        // намерения: его и держим, пока человек не выберет другой (XIC-110)
        if (Safe<PerfMode?>(() => _mifs.GetPerfMode(), null) is PerfMode started) _hold.Choose(started);

        // слушатель клавиш прошивки + значок по реальному режиму (и его лёгкий опрос)
        _events.Start();
        _icon.Start();

        // индикатор-метрика (XIC-35): только при включённой опции
        if (_cfg.TrayMetricEnabled) StartMetric();

        // наблюдение за порогом заряда: таймер стартует, только если «беречь» включено и мы
        // на зарядке (сам вебхук — ещё и по настройке; без адреса событие никуда не идёт)
        _chargeLimit.Rearm();

        // HTTP API: поднять хост, если фича включена (api.json); firewall на старте не трогаем —
        // правило создаётся/удаляется только явным тумблером во вкладке (как schtasks у автозапуска)
        if (_api.Enabled) StartApiHost();

        // «Прогрев» трей-меню: без него самый первый клик по значку проглатывается —
        // первый показ ContextMenuStrip после старта инициализирует ленивые ресурсы
        // (хэндл меню, первый WMI-вызов в BuildMenu, передний план приложения), и до
        // этого показ закрывается сразу. Делаем это сами на первом холостом ходу цикла
        // сообщений, за экраном и с мгновенным закрытием — пользователь ничего не видит.
        _osd.BeginInvoke(new Action(_menu.Prime));

        // Одноразовая подсказка первого запуска: как открыть панель и меню — иначе
        // самая богатая поверхность (QuickPanel) остаётся спрятанной за Mi-кнопкой.
        // Заодно предлагаем ярлык в «Пуск» (XIC-106): сами без спроса не создаём, клик по тосту —
        // и есть спрос; дальше тот же тумблер в «Общих»
        if (!_cfg.FirstRunShown)
        {
            _cfg.FirstRunShown = true;
            _cfg.Save();
            bool offer = !AppController.StartMenuEnabled;
            Balloon(10000, Loc.T("toast.firstrun.title"),
                offer ? $"{Loc.T("toast.firstrun.text")}\n{Loc.T("toast.firstrun.startmenu")}" : Loc.T("toast.firstrun.text"),
                onClick: offer ? AddStartMenuFromToast : null);
        }

        // Проверка обновления — с задержкой и в фоне: старт не замедляем, сеть в UI-поток не тащим
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await _controller.CheckUpdatesAsync(force: false).ConfigureAwait(false);
        });
    }

    // Новая версия: тост показываем ОДИН раз на версию (сразу помечаем её как показанную),
    // клик открывает страницу релиза. Отметка на «О программе» остаётся в любом случае.
    private void OnUpdateFound(ReleaseInfo release)
    {
        // колбэк приходит с фонового потока — в UI через форму OSD (NotifyIcon сам не Control)
        Safe(() =>
        {
            _osd.BeginInvoke(new Action(() =>
            {
                UpdateCheck.MarkNotified(_cfg, release);
                Balloon(10000, Loc.T("toast.update.title"), Loc.T("toast.update.text", release.Tag),
                    onClick: () => ShellOpen.OpenUrl(release.Url));
            }));
            return true;
        }, false);
    }

    // Все тосты — через это: действие по клику ставится заново на каждом показе (см. _balloonClick)
    private void Balloon(int ms, string title, string text, ToolTipIcon icon = ToolTipIcon.None, Action? onClick = null)
    {
        _balloonClick = onClick;
        _tray.ShowBalloonTip(ms, title, text, icon);
    }

    // Клик по приветствию первого запуска — согласие на ярлык в «Пуске» (XIC-106). Итог говорим
    // тем же тостом: человек кликнул по уведомлению и ждёт ответа там же
    private void AddStartMenuFromToast()
    {
        bool ok = AppController.ToggleStartMenu(true);
        Balloon(6000, Loc.T("app.name"), Loc.T(ok ? "toast.startmenu.added" : "toast.startmenu.failed"),
            ok ? ToolTipIcon.None : ToolTipIcon.Warning);
    }

    /// <summary>
    /// Будильник второй копии (XIC-106): запуск ярлыком при работающем приложении открывает окно
    /// настроек здесь. showNow — нас самих только что запустили ярлыком.
    /// </summary>
    public void AttachWake(InstanceWake wake, bool showNow)
    {
        // колбэк — с пула; NotifyIcon не Control, маршалим через форму OSD, как остальные
        wake.Listen(() => _osd.BeginInvoke(new Action(ShowSettingsWindow)));
        if (showNow) _osd.BeginInvoke(new Action(ShowSettingsWindow));
    }

    // Окно уже открыто — только вывести вперёд: Popup пересобирает вкладки, и человек потерял бы,
    // где был. Закрыто — открыть как обычно.
    private void ShowSettingsWindow()
    {
        if (_settings is { IsDisposed: false, Visible: true } s) s.Reveal();
        else OpenSettings();
    }

    // Тултип трея: имя • режим • заряд (NotifyIcon.Text ограничен 127 символами).
    private static string TrayText(PerfMode? mode)
    {
        string s = Loc.T("app.name");
        if (mode is PerfMode m && ModeUi.Key(m) is string key) s += " • " + Loc.T(key);
        if (NativePowerStatus.Read().BatteryPercent is int pct) s += $" • {pct}%";
        return s.Length <= 127 ? s : s[..127];
    }

    private void OnUserPref(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General) return;
        _menu.ThemeChanged(); // перекрасить меню, если тема реально сменилась
        _icon.ThemeChanged(); // перечитать цвет панели задач и перерисовать значок
        _metric?.ThemeChanged(); // цифра индикатора — тем же контрастом к панели
        // флайауты в режиме «как в Windows» следуют теме тоже; в остальных Apply — no-op
        FlyoutPalette.Apply(_cfg.FlyoutTheme);
        RepaintFlyouts();
        // открытое окно настроек перечитывает тему «на лету» (Фаза 6.4)
        if (_settings is { IsDisposed: false, Visible: true }) _settings.ThemeChanged();
    }

    // Перерисовать видимые флайауты после смены их палитры (закрытые перерисуются при показе)
    private void RepaintFlyouts()
    {
        if (_panel.Visible) _panel.Invalidate();
        if (_monitor is { Visible: true }) _monitor.Invalidate();
        if (_osd.Visible) _osd.Invalidate();
    }

    private void OnKey(byte code, byte value)
    {
        if (!_panel.IsHandleCreated) return;
        _panel.BeginInvoke(() => _router.Handle(code, value)); // все события — в UI-поток
    }

    private void OnMicKey(byte value)
    {
        bool mute = value == 0; // лампа горит (0) = замьютить системный микрофон
        using (var mic = new MicControl())
            if (mic.Available) mic.SetMute(mute);
        _osd.Flash(mute ? OsdKind.MicOff : OsdKind.MicOn, Loc.T(mute ? "osd.mic.off" : "osd.mic.on"));
    }

    // Fn-Lock переключает сама прошивка, событие сообщает новое состояние — показываем OSD.
    // value=1 (замок закрыт) = классические F1–F12, мультимедиа отключены (проверено на TM2424).
    private void OnFnLockKey(byte value)
    {
        if (_cfg.HiddenLockOsd.Contains(LockOsd.FnLock)) return;
        bool on = value != 0;
        _osd.Flash(on ? OsdKind.FnLockOn : OsdKind.FnLockOff,
                   Loc.T("osd.fnlock"), Loc.T(on ? "osd.fnlock.on" : "osd.fnlock.off"));
    }

    private void OnBacklightKey(byte value)
    {
        string sub = value switch
        {
            0x00 => Loc.T("osd.off"),
            0x80 => Loc.T("osd.auto"),
            _ => Loc.T("osd.backlight.level", value * 10), // уровни 0–10 → проценты (5→50%, 10→100%)
        };
        var kind = value switch
        {
            0x00 => OsdKind.BacklightOff,
            0x80 => OsdKind.BacklightAuto,
            <= 5 => OsdKind.BacklightMid,
            _ => OsdKind.Backlight,
        };
        _osd.Flash(kind, Loc.T("osd.backlight"), sub);
    }

    private void OnProjectionWarningKey(byte value)
    {
        if (value == 2) WeakChargerOsd();
        else Log.Write($"Key: неизвестное значение проекции/питания value=0x{value:X2}");
    }

    // Аппаратная клавиша герцовки. Гейт проверяем здесь, а не только в общем методе:
    // молчащая клавиша без следа в журнале выглядит как поломка и мешает разбирать отчёты.
    private void OnRefreshRateKey(byte value)
    {
        Log.Write($"Key: смена частоты value=0x{value:X2} — запускаем цикл");
        if (!_cfg.RefreshRateFeature)
        {
            Log.Write("Key: управление частотой отключено — экран не трогаем");
            return;
        }
        _ = CycleRefreshRateAsync();
    }

    // Общий путь клавиши герцовки и назначаемого действия «hz» (XIC-58): на моделях без
    // аппаратной клавиши цикл вешается на любую другую. Смена видеорежима может занять
    // секунды, поэтому не держим UI-поток. После await возвращаемся в него для OSD и
    // сохранения профиля; Cycle сам сериализует быстрые нажатия. Task, а не async void:
    // глобального обработчика исключений у нас нет, и вылет отсюда уронил бы приложение.
    private async Task CycleRefreshRateAsync()
    {
        try
        {
            // снимок выбора: список читается в фоне, а править его могут из настроек
            int[]? chosen = _cfg.CycleRefreshRates?.ToArray();
            int? hz = await Task.Run(() => RefreshRate.Cycle(chosen));
            if (hz is not int current)
            {
                // Закрытая крышка / «только внешний экран» штатны: не рисуем ложную ошибку.
                Log.Write("Key: частоту не сменили — встроенная панель не активна или режимы недоступны");
                return;
            }

            RefreshRate.RememberCycleForHold(_cfg, _power.IsOnline, current);
            Log.Write($"Key: частота встроенной панели = {current} Гц");

            // Приложение могло закрыться, пока драйвер переключал видеорежим.
            if (_osd.IsDisposed || !_osd.IsHandleCreated) return;
            _osd.Flash(OsdKind.RefreshRate, Loc.T("osd.hz", current));
        }
        catch (Exception ex) { Log.Ex("RefreshRate.Cycle.key", ex); }
    }

    // Предупреждение о слабом блоке приходит двумя путями (0x0C и проекция с value=2), и оба
    // ведут сюда. Гейт — тот же тумблер, что у бейджа ватт в OSD зарядки: человек, выключивший
    // «ватты зарядника», выключил именно этот разговор, и обходить его с другой стороны нечестно.
    // В журнал пишем всегда — событие прошивки интересно при разборе отчётов независимо от OSD.
    private void WeakChargerOsd()
    {
        Log.Write("Key: прошивка сообщила о слабом блоке питания");
        if (_cfg.ChargerWattsOsd) _osd.Flash(OsdKind.Error, Loc.T("osd.charger.weak"));
    }

    // Физическая клавиша уже сменила режим в EC: только синхронизируем сохранённое состояние
    // и UI. Повторная запись была бы лишней и могла бы вызвать второй переход прошивки.
    private void OnPerformanceKey(byte value)
    {
        // Значению из уведомления верить НЕЛЬЗЯ. На TM2113 штатная Fn+K перебирает три кода
        // (0x01/0x03/0x02), а прошивка принимает только два: на 0x03 клавиша объявляет Турбо,
        // в который машина не входит — владелец так и написал, «pretends to change the mode»
        // (issue #37, подтверждено свипом 0x01..0x0F). Доверившись value, мы показали бы OSD
        // «Турбо» и запомнили режим, которого нет. Правило то же, что для ответа на запись:
        // спрашиваем прошивку. Не ответила — показываем объявленное, но помечаем в журнале.
        var actual = Safe<PerfMode?>(() => _mifs.GetPerfMode(), null);
        // каждое событие — в журнал, и неизвестные коды тоже (0x07/0x08 у RedmiBook Pro 16 2025):
        // без этого отчёт «режим сам сбрасывается» не разобрать (XIC-110)
        Log.Write(ModeUi.EventLine(value, actual, _power.IsOnline));
        if (ModeUi.FromHotkeyValue(value) is not PerfMode announced) return;

        // 0x16 приходит на ЛЮБУЮ смену режима — и на чужую, и на нашу собственную, причём на
        // TM2424 парами: в журнале 45 событий, всегда по два на одно переключение (на TM2113 —
        // по одному, это модельное). Без этой проверки одно нажатие Mi-кнопки давало бы три OSD
        // подряд: наш собственный плюс два от эха. Тот же приём, что у яркости — помним, что
        // показали сами, и молчим, когда железо сообщает ровно это. Отвергнутый прошивкой код
        // сюда же и попадает: режим не изменился, значит и говорить не о чем.
        var mode = actual ?? announced;
        // режим питания Windows (XIC-96) — до дедупликации: эхо нашей же смены здесь гасится
        _controller.SyncPowerMode();

        // Смена в первые секунды после смены питания — прошивка, а не человек (XIC-110): на
        // RedmiBook Pro 16 2025 с зарядкой 140 Вт она сама уходит в Auto. Не запоминаем (иначе
        // RememberMode испортил бы восстанавливаемый режим), OSD не показываем, выбор возвращаем.
        var (accept, restore) = _hold.Firmware(mode, Environment.TickCount64, ProfileMode(_power.IsOnline));
        if (!accept)
        {
            if (restore is PerfMode back) RestoreMode(back, mode);
            _shownMode = restore ?? mode;
            _icon.Refresh();
            if (_panel.Visible) _panel.RefreshUi();
            return;
        }

        if (mode == _shownMode) return;
        _shownMode = mode;

        _cfg.RememberMode(mode);
        if (_panel.Visible) _panel.RefreshUi();
        else _osd.Flash(ModeUi.Kind(mode), Loc.T(ModeUi.Key(mode) ?? "mode.auto"));
        _icon.Refresh();
    }

    private void ShowToggleOsd(OsdKind kind, string titleKey, bool? on = null) =>
        _osd.Flash(kind, Loc.T(titleKey), on is bool state ? Loc.T(state ? "osd.on" : "osd.off") : null);

    /// <summary>
    /// То же, но для клавиш-фиксаторов: их уведомление можно выключить по отдельности.
    /// Caps Lock жмут часто и не всегда нарочно (в играх он бывает игровой клавишей), а плашка
    /// висит секунды — поэтому выключатель нужен именно здесь, а не у OSD вообще.
    /// </summary>
    private void ShowLockOsd(LockOsd lockKey, OsdKind kind, string titleKey, bool? on = null)
    {
        if (_cfg.HiddenLockOsd.Contains(lockKey)) return;
        ShowToggleOsd(kind, titleKey, on);
    }

    // Флаг «сессия заблокирована»: прочие типы SessionSwitch (logon/logoff/remote) не трогают —
    // logoff и так завершает приложение, а RDP-переключения к видимости OSD отношения не имеют
    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock) _locked = true;
        else if (e.Reason == SessionSwitchReason.SessionUnlock) _locked = false;
    }

    // Resume/StatusChange приходят уже в UI-потоке (маршалит SystemEventsSource);
    // Suspend — синхронно с потока SystemEvents, но мы его отфильтровываем первой строкой.
    private void OnPower(PowerModes mode)
    {
        if (mode is not (PowerModes.StatusChange or PowerModes.Resume)) return;
        bool online = PowerLine.IsOnline();
        if (online == _lastOnline) return;   // только реальный переход AC↔батарея
        _lastOnline = online;

        // событие смены режима могло прийти раньше этого уведомления и сойти за Fn+K — тогда
        // это была прошивка: вернуть запомненный режим (сам режим вернёт сверка через паузу)
        if (_hold.PowerChanged(Environment.TickCount64) && _hold.Intended is PerfMode intended)
            _cfg.RememberMode(intended);

        // «В дорогу»: отключили зарядник — режим сбрасывается (следующее подключение снова 80%);
        // подключили при активном режиме — заново ждём 100%.
        if (_cfg.TravelMode)
        {
            if (!online) _controller.DisableTravel();
            else _travel.Rearm(); // подключили при активном режиме — заново ждём 100%
        }

        // порог заряда: на отключении взводимся заново, на подключении начинаем следить
        _chargeLimit.Rearm();

        // Видимость режимов своя у сети и у батареи (XIC-65) — на переходе пересобираем
        // набор, иначе меню и панель показывали бы состав от прошлого источника
        _controller.ReloadModeVisibility();

        ShowPowerOsd(online);
        LogModeAfterPower(online);
    }

    // На части моделей прошивка сама сбрасывает режим при смене питания (issue #109). Режим
    // сразу и через паузу — по паре строк видно, кто и когда его сменил (XIC-110). Через паузу
    // заодно сверка: событие о сбросе могло прийти до уведомления о питании или не прийти вовсе.
    // На пуле: ожидание и WMI-чтение UI-потоку ни к чему.
    private void LogModeAfterPower(bool online)
    {
        const int LaterMs = 3000;
        _ = Task.Run(async () =>
        {
            var right = Safe<PerfMode?>(() => _mifs.GetPerfMode(), null);
            await Task.Delay(LaterMs);
            var later = Safe<PerfMode?>(() => _mifs.GetPerfMode(), null);
            Log.Write(ModeUi.PowerLine(online, right, later, LaterMs));
            if (_hold.Check(later, Environment.TickCount64, ProfileMode(online)) is PerfMode back)
                RestoreMode(back, later);
        });
    }

    // Режим «Профилей питания» для источника — он важнее последнего выбора (null — «не менять»)
    private PerfMode? ProfileMode(bool online) =>
        _cfg.PowerProfiles ? (online ? _cfg.AcPerfMode : _cfg.BatteryPerfMode) : null;

    // Вернуть режим, который прошивка сменила на смене питания (XIC-110). Мимо AppController.Apply
    // намеренно: отказ здесь (Full-speed на батарее) — не повод учить «режим не поддерживается».
    // Эхо 0x16 от нашей записи придёт в том же окне и выбором не посчитается.
    private void RestoreMode(PerfMode back, PerfMode? was) => _ = Task.Run(() =>
    {
        bool ok = Safe(() => _mifs.SetPerfMode(back), false);
        Log.Write(ModeUi.RestoreLine(was, back, ok));
        if (!_panel.IsHandleCreated) return;
        _panel.BeginInvoke(() =>
        {
            _icon.Refresh();
            if (_panel.Visible) _panel.RefreshUi();
        });
    });

    private void ShowPowerOsd(bool online)
    {
        int? pct = NativePowerStatus.Read().BatteryPercent;
        string? sub = pct is int level ? Loc.T("osd.level", level) : null;

        // авто-герцовка включена — дописываем фактическую частоту (ближайшую поддерживаемую;
        // сам переход сделает RefreshRateGuard после дебаунса)
        if (_cfg.AutoRefreshRate &&
            RefreshRate.Resolve(online ? _cfg.AcRefreshRate : _cfg.BatteryRefreshRate) is int real)
        {
            string hz = Loc.T("osd.hz", real);
            sub = sub is null ? hz : $"{sub} • {hz}";
        }

        if (online)
        {
            // мощность адаптера задаёт бейдж-оверлей качества зарядника и подпись; сам заряд
            // (лимит 80/100 или «В дорогу») — это база иконки. Два независимых измерения.
            // ADPW=0 → не-PD БП, мощность неизвестна (серый «?»); >0 и ниже порога → медленный («!»).
            int watts = Safe(() => _mifs.GetAdapterWatts(), 0);
            var badge = ChargeBadge.None;
            string? note = null;
            if (_cfg.ChargerWattsOsd)
            {
                if (watts == 0) { badge = ChargeBadge.NoPd; note = Loc.T("osd.charger.nopd"); }
                else
                {
                    note = Loc.T("osd.charger.watts", watts);
                    if (_cfg.WeakChargerWatts > 0 && watts < _cfg.WeakChargerWatts) badge = ChargeBadge.Slow;
                }
            }

            if (_cfg.TravelMode)
                _osd.Flash(OsdKind.Travel, Loc.T("osd.travel"), Append(Loc.T("osd.travel.sub", _cfg.TravelPercent()), note), badge);
            else if (_cfg.ChargeCare)
                _osd.Flash(OsdKind.ChargingLimited, Loc.T("osd.charging.limited", _cfg.CarePercent()), Append(sub, note), badge);
            else
                _osd.Flash(OsdKind.Charging, Loc.T("osd.charging"), Append(sub, note), badge);
        }
        else
        {
            _osd.Flash(OsdKind.OnBattery, Loc.T("osd.onbattery"), sub);
        }
    }

    // Склейка строк подписи OSD через « • » (любая часть может быть null).
    private static string? Append(string? a, string? b) => a is null ? b : b is null ? a : $"{a} • {b}";

    // Жест выключен: действие слота — "none" (null = ещё не мигрированный конфиг, жест жив).
    private static bool IsNone(string? action) =>
        string.Equals(action, "none", StringComparison.OrdinalIgnoreCase);

    // ---- HTTP API (XIC-13) ----

    // Поднять хост по текущим настройкам. Команды маршалим в UI-поток через _osd (хэндл форсирован
    // в ctor) — запросы приходят с пула потоков, а контроллер трогает конфиг/OSD/значок.
    private void StartApiHost()
    {
        var router = new ApiRouter(_api)
        {
            SetMode = m => _osd.BeginInvoke(new Action(() => _controller.SetMode(m))),
            SetCare = on => _osd.BeginInvoke(new Action(() => _controller.ToggleCare(on))),
            SetTravel = on => _osd.BeginInvoke(new Action(() => _controller.SetTravel(on))),
            // контроллер умеет только переключать сову — приводим к желаемому состоянию сами
            SetOwl = on => _osd.BeginInvoke(new Action(() => { if (_cfg.Awake != on) _controller.ToggleAwake(); })),
            OwlFeature = () => _cfg.OwlMode,
            ScreenOff = KeyActions.ScreenOff, // сам уходит на пул — маршалить в UI-поток незачем
            Status = ApiStatusSnapshot,
        };
        // занятый порт и т.п. — API просто не поднялся (ошибка в логе), приложение живёт дальше
        _apiHost = Safe<HttpApi?>(() => new HttpApi(_api, router), null);
    }

    // Вкладка «HTTP API» изменила настройки: сохранить api.json (с ACL) и пересоздать хост.
    // Firewall-правило — только здесь, по явному действию пользователя (LAN-режим вкл/выкл).
    private void ApiApplied()
    {
        ApiSettingsStore.Save(_api);
        _apiHost?.Dispose();
        _apiHost = null;
        if (_api.Enabled) StartApiHost();
        bool fw = _api.Enabled && _api.LanAccess;
        int port = _api.Port;
        Task.Run(() => ApiFirewall.Set(fw, port)); // netsh с WaitForExit — не на UI-потоке
    }

    // «Проверить» на вкладке: послать событие прямо сейчас — тем же путём и с тем же телом,
    // что и настоящее (иначе проверка проверяла бы не то). Результат возвращаем в UI-поток:
    // вкладка пишет его на самой кнопке, как это делает «Проверить обновления».
    private void TestWebhook(Action<bool> done)
    {
        if (!Webhook.IsAllowed(_api.WebhookUrl)) { done(false); return; }
        string url = _api.WebhookUrl!;
        string json = Webhook.Payload("test", _cfg.CarePercent(), ApiStatusSnapshot(), hardwareLimit: !_cfg.ChargeLimitUnsupported);
        _ = Task.Run(async () =>
        {
            bool ok = await Webhook.SendAsync(url, json).ConfigureAwait(false);
            // окно настроек могли закрыть, пока мы ждали ответ — тогда результат некому показать
            try { _osd.BeginInvoke(new Action(() => done(ok))); }
            catch (ObjectDisposedException) { /* уходим молча: в лог уже записано */ }
        });
    }

    // Снимок для GET /status: конфиг + PowerStatus (мгновенно), режим/здоровье — WMI/MIFS
    // (мы на потоке API, не UI). PowerDraw под замком: запросы могут прийти параллельно.
    private ApiStatus ApiStatusSnapshot()
    {
        var ps = NativePowerStatus.Read();
        int? pct = ps.BatteryPercent;
        float? watts = null;
        lock (_apiLock)
        {
            _apiDraw ??= new PowerDraw();
            if (_apiDraw.TryReadWatts(out float w) && !float.IsNaN(w)) watts = w;
        }
        var mode = Safe<PerfMode?>(() => _mifs.GetPerfMode(), null);
        return new ApiStatus(
            mode?.ToString() ?? "unknown",
            _cfg.ChargeCare, _cfg.TravelMode, _cfg.Awake,
            pct, PowerLine.IsOnline(ps.LineStatus), watts,
            BatteryReportCached().HealthPercent);
    }

    // Отчёт о батарее с TTL-кэшем — общий для BatteryTab и /status (см. комментарий у кэша).
    private SystemIntegration.BatteryReport BatteryReportCached()
    {
        lock (_apiLock)
        {
            if (_batteryCache is (var cached, var at) && Environment.TickCount64 - at < BatteryReportTtlMs)
                return cached; // свежий кэш — WMI/MIFS не трогаем
            var r = SystemIntegration.BatteryInfo.Read(); // штатные WMI-классы (циклы, ёмкость, износ)
            // здоровья в WMI нет → падаем на SOH1 из прошивки (MIFS), это тоже оценка ёмкости
            if (r.HealthPercent is null && Safe(() => _mifs.GetBatteryHealth(), (int?)null) is int soh && soh > 0)
                r = r with { HealthPercent = soh };
            _batteryCache = (r, Environment.TickCount64);
            return r;
        }
    }

    private SettingsForm? _settings;

    // Открыть окно настроек (лениво создаётся, дальше — из спрятанного состояния).
    private void OpenSettings()
    {
        if (_settings is null || _settings.IsDisposed)
        {
            var act = new SettingsActions
            {
                GetAutoStart = () => _controller.AutoStartEnabled,
                SetAutoStart = _controller.ToggleAutoStart,
                GetStartMenu = () => AppController.StartMenuEnabled,
                SetStartMenu = on => AppController.ToggleStartMenu(on),
                Languages = () => _controller.Languages,
                CurrentLanguage = () => _controller.CurrentLanguage,
                SetLanguage = _controller.SetLanguage,
                SetFlyoutTheme = _controller.SetFlyoutTheme,
                SetModeVisibleFor = (m, on, online) => _controller.SetModeVisible(m, on, online),
                HiddenModesFor = _controller.HiddenModesFor,
                CanHideModeFor = _controller.CanHideModeFor,
                IsOnlineNow = PowerLine.IsOnline,
                GetStartStrategy = () => _controller.CurrentStartStrategy,
                SetStartStrategy = _controller.SetStartStrategy,
                SetProfileMode = _controller.SetProfileMode,
                SetRememberBrightness = _controller.SetRememberBrightness,
                SetBrightnessCap = _controller.SetBrightnessCap,
                SetBrightnessCaps = _controller.SetBrightnessCaps,
                // предупреждаем, если адаптивная яркость включена хоть для одного источника:
                // лимит не сработает ровно тогда, когда питание переключится на него
                IsAdaptiveBrightness = () => AdaptiveBrightness.IsEnabled(true) || AdaptiveBrightness.IsEnabled(false),
                SetAutoBrightness = _controller.SetAutoBrightness,
                SetAutoBrightnessLearning = _controller.SetAutoBrightnessLearning,
                SetAutoBrightnessRevert = _controller.SetAutoBrightnessRevert,
                IsAlsAvailable = () => _controller.AlsAvailable,
                CurrentLux = () => _controller.CurrentLux,
                WatchLux = _controller.WatchLux,
                SetBrightnessMedianSec = _controller.SetBrightnessMedianSec,
                ResetBrightnessCurve = _controller.ResetBrightnessCurve,
                BrightnessCurvePoints = _controller.BrightnessCurvePoints,
                SetBrightnessCurve = _controller.SetBrightnessCurve,
                SetAutoHz = _controller.ToggleAutoHz,
                SetRefreshRateFeature = _controller.ToggleRefreshRateFeature,
                SetHoldRefreshRate = _controller.SetHoldRefreshRate,
                SetRefreshRates = _controller.SetRefreshRates,
                SetCycleRate = _controller.SetCycleRate,
                SetCheckUpdates = _controller.SetCheckUpdates,
                GetUpdate = () => _controller.Update,
                GetUpdateStatus = () => _controller.LastUpdateCheck,
                CheckUpdatesNow = done => _ = Task.Run(async () =>
                {
                    await _controller.CheckUpdatesAsync(force: true).ConfigureAwait(false);
                    // перерисовать вкладку с найденной версией — обратно в UI-поток
                    _osd.BeginInvoke(done);
                }),
                GetDriverCheck = () => _controller.DriverCheck,
                CheckDriversNow = done => _ = Task.Run(async () =>
                {
                    var run = _controller.CheckDriversAsync();
                    _osd.BeginInvoke(done); // сразу — показать «Проверяю…»
                    await run.ConfigureAwait(false);
                    _osd.BeginInvoke(done); // и с результатом
                }),
                GetOemService = _controller.GetOemServiceView,
                SetPowerModeSync = _controller.SetPowerModeSync,
                PowerModeSyncBlocked = () => _controller.PowerModeSyncBlocked,
                OpenDriversTab = () => _settings?.ShowTab("settings.tab.drivers"),
                SetOemService = (name, on, done) =>
                {
                    // запоминание типа запуска — в UI-потоке (мы в нём: клик по кнопке), ожидание службы — на пуле
                    var run = _controller.SetOemServiceAsync(name, on);
                    _osd.BeginInvoke(done); // сразу — показать «Отключаю…»
                    _ = run.ContinueWith(_ => _osd.BeginInvoke(done), TaskScheduler.Default); // и с результатом
                },
                SetTouchpadDeadZone = _controller.SetTouchpadDeadZone,
                SetTouchpadDeadZoneMm = _controller.SetTouchpadDeadZoneMm,
                SetTouchpadEdgeSliders = _controller.SetTouchpadEdgeSliders,
                SetTouchpadEdgeWidthMm = _controller.SetTouchpadEdgeWidthMm,
                SetTouchpadEdgeSwipes = _controller.SetTouchpadEdgeSwipes,
                SetTouchpadEdgeSwap = _controller.SetTouchpadEdgeSwap,
                SetTouchpadEdgeHaptics = _controller.SetTouchpadEdgeHaptics,
                SetTouchpadEdgeHapticsMs = _controller.SetTouchpadEdgeHapticsMs,
                SetTouchpadSlideStrength = _controller.SetTouchpadSlideStrength,
                SetTouchpadHeavyPress = _controller.SetTouchpadHeavyPress,
                SetTouchpadHeavyPressCommand = _controller.SetTouchpadHeavyPressCommand,
                GetTouchpadHaptics = () => _controller.TouchpadHaptics,
                SetTouchpadVibration = _controller.SetTouchpadVibration,
                SetTouchpadPressure = _controller.SetTouchpadPressure,
                SetOwlFeature = _controller.ToggleOwlFeature,
                SetCareLimit = _controller.SetCareLimit,
                SetTravelLimit = _controller.SetTravelLimit,
                SoftChargeApplied = _chargeLimit.Rearm,
                GetBatteryReport = BatteryReportCached,
                GetApiSettings = () => _api,
                ApiApplied = ApiApplied,
                CopilotKeyChanged = () => _copilotKey.Sync(_cfg.CopilotKeyAction),
                TestWebhook = TestWebhook,
                TrayMetricApplied = TrayMetricApplied,
                SetOsdPosition = p => { _cfg.OsdPosition = p; _cfg.Save(); OsdApplied(); },
                SetOsdDuration = ms => { _cfg.OsdDurationMs = ms; _cfg.Save(); OsdApplied(); },
                // прозрачность сразу видна на примере — выбирают глазами (XIC-98)
                SetOsdTransparency = pct => { _cfg.OsdTransparencyPercent = OsdOpacity.Clamp(pct); _cfg.Save(); PreviewOsd(); },
                SetLockOsd = SetLockOsd,
                PreviewOsd = PreviewOsd,
            };
            _settings = new SettingsForm(_cfg, act);
        }
        _settings.Popup();
    }

    private MonitorForm? _monitor;

    private void ShowMonitor()
    {
        _monitor ??= new MonitorForm(_cfg, _mifs);
        _monitor.Popup();
    }

    // ---- Индикатор-метрика в трее (XIC-35) ----

    // Маршал-контрол — OSD-форма (её хэндл форсирован в ctor); клик по индикатору открывает «Монитор»
    private void StartMetric()
    {
        _metric = new TrayMetricIcon(_cfg, _osd, ShowMonitor);
        _metric.Start();
    }

    // Вкладка настроек изменила индикатор: вкл/выкл — создание/уничтожение целиком
    // (выключено = объекта не существует, ноль нагрузки), метрика/период — на лету
    private void TrayMetricApplied()
    {
        if (!_cfg.TrayMetricEnabled) { _metric?.Dispose(); _metric = null; return; }
        if (_metric is null) StartMetric();
        else _metric.SettingsChanged();
    }

    // ---- Уведомления (XIC-67) ----

    // Вкладка изменила вид OSD: переносим в форму. Видимость самих плашек-фиксаторов
    // спрашивается из конфига в момент показа, переносить её никуда не нужно.
    private void OsdApplied()
    {
        _osd.DurationMs = _cfg.OsdDurationMs;
        _level.DurationMs = _cfg.OsdDurationMs;
        _osd.Position = _cfg.OsdPosition;
        _osd.SetTransparency(_cfg.OsdTransparencyPercent);
    }

    // Показывать ли плашку этого фиксатора. Храним СКРЫТЫЕ (как HiddenModes у режимов):
    // фиксатор, о котором конфиг не знает, виден по умолчанию.
    private void SetLockOsd(LockOsd lockKey, bool show)
    {
        if (show) _cfg.HiddenLockOsd.Remove(lockKey);
        else if (!_cfg.HiddenLockOsd.Contains(lockKey)) _cfg.HiddenLockOsd.Add(lockKey);
        _cfg.Save();
    }

    // «Показать пример» — позицию и длительность вслепую не настраивают. Показываем настоящий
    // OSD настоящим путём: что увидел человек в примере, то и увидит в работе.
    private void PreviewOsd()
    {
        OsdApplied();
        _osd.Flash(OsdKind.CapsLockOn, Loc.T("osd.capslock"), Loc.T("osd.on"));
    }

    // Для действия клавиши "monitor": повторное нажатие прячет виджет
    private void ToggleMonitor()
    {
        if (_monitor?.Visible == true) _monitor.Hide();
        else ShowMonitor();
    }

    private static T Safe<T>(Func<T> f, T fallback,
        [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        try { return f(); }
        catch (Exception ex) { Log.Ex($"TrayApp.{caller}", ex); return fallback; }
    }

    public void Dispose()
    {
        _controller.Shutdown(); // вернуть действие крышки (сова)

        _apiHost?.Dispose();    // остановить слушатель API (firewall-правило не трогаем — фича включена)
        _apiDraw?.Dispose();

        _power.PowerModeChanged -= OnPower;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.UserPreferenceChanged -= OnUserPref;
        _copilotKey.Dispose();
        _mi.Dispose();
        // _events / guard-ы / IPowerEvents / IMifsClient диспоузит DI-провайдер
        // (в обратном порядке создания), TrayApp ими не владеет
        _metric?.Dispose(); // значок индикатора гасится до основного (Visible=false внутри)
        _osd.Dispose();
        _level.Dispose();
        _panel.Dispose();
        _settings?.Dispose();
        _monitor?.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _menu.Dispose();
        TrayIcons.DisposeAll();
    }
}
