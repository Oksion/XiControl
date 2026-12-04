using System.Text.Json.Serialization;
using XiControl.Wmi;

namespace XiControl.Config;

/// <summary>Якорная точка кривой авто-яркости: «при таком свете — такая яркость» (XIC-30).</summary>
public sealed class BrightnessPoint
{
    public float Lux { get; set; }
    public int Percent { get; set; }
}

/// <summary>Настройки приложения. Хранятся в %APPDATA%\XiControl\config.json.</summary>
public sealed class AppConfig
{
    /// <summary>Язык интерфейса — культурный код (напр. «ru»); null = определить по языку ОС.
    /// Старые конфиги хранили индекс (0/1/2) — мигрируется конвертером.</summary>
    [JsonConverter(typeof(LegacyLanguageConverter))]
    public string? Language { get; set; }

    /// <summary>Одноразовая подсказка при первом запуске уже показана (balloon-tip трея).</summary>
    public bool FirstRunShown { get; set; } = false;

    /// <summary>Тема панелей/OSD/«Монитора»: null — тёмная (исторический вид),
    /// "light" — светлая, "system" — следовать теме приложений Windows.</summary>
    public string? FlyoutTheme { get; set; }

    public bool ChargeCare { get; set; } = false;

    /// <summary>
    /// Порог «беречь батарею», % — значение X, когда ChargeCare=true. Пресеты 40/50/60/70/80
    /// (см. <see cref="Mifs.ChargeCarePresets"/>); панель/меню переключают ChargeCare между этим X
    /// и 100%. Дефолт 80 = прежнее поведение, поэтому старые config.json мигрируются автоматически
    /// (поля нет → дефолт 80). Невалидное (руками правленное) значение гасится фолбэком к 80 на месте.
    /// </summary>
    public int CareLimitPercent { get; set; } = Mifs.ChargeThresholdPercent;

    // ---- Программный порог заряда (XIC-74): для моделей, где аппаратного лимита нет ----

    /// <summary>
    /// Прошивка отказалась ставить порог заряда — на этой машине группы 0x10/0x02 нет
    /// (подтверждено на TM2113). Выучивается по факту отказа и снимается при первом успехе:
    /// гадать по модели не нужно, железо отвечает само. Ровно этот признак включает показ
    /// программного порога — костыль не предлагается там, где есть настоящий лимит.
    /// </summary>
    public bool ChargeLimitUnsupported { get; set; }

    /// <summary>Предупреждать, когда заряд дошёл до <see cref="SoftChargeLimitPercent"/>.
    /// Это подсказка «пора выдернуть», а не защита: зарядку мы остановить не можем.
    /// Выключено — опроса батареи нет вовсе.</summary>
    public bool SoftChargeAlert { get; set; }

    /// <summary>Порог программного предупреждения, %. Шага прошивки здесь нет — считаем сами,
    /// поэтому набор свободнее аппаратного (50–95 с шагом 5).</summary>
    public int SoftChargeLimitPercent { get; set; } = 80;

    /// <summary>Сопровождать предупреждение звуком: человек по условию задачи не смотрит на
    /// экран — ему надо встать и выдернуть провод.</summary>
    public bool SoftChargeAlertSound { get; set; } = true;

    /// <summary>Через сколько минут напомнить, если зарядник всё ещё в розетке (config-only).</summary>
    public int SoftChargeRepeatMin { get; set; } = 15;

    /// <summary>Сколько напоминаний максимум за одну зарядку, кроме первого (config-only).
    /// 0 — не напоминать вовсе: сказали один раз и молчим.</summary>
    public int SoftChargeRepeatMax { get; set; } = 3;

    public bool AutoStart { get; set; } = false;

    /// <summary>Логировать ошибки и проблемы в %APPDATA%\XiControl\log.txt.
    /// false — не пишется вообще ничего (диагностика по отчётам станет невозможна).</summary>
    public bool LogEnabled { get; set; } = true;

    /// <summary>
    /// Проверять выход новых версий (один HTTPS-запрос к GitHub, не чаще раза в сутки).
    /// false — приложение не стучится в сеть вообще: тумблер и есть выключатель трафика,
    /// поэтому отдельного «offline»-флага в конфиге нет.
    /// </summary>
    public bool CheckUpdates { get; set; } = true;

    /// <summary>Версия, про которую уже показывали тост, — повторно не напоминаем.
    /// Про следующую напомним. Отметка на «О программе» остаётся в любом случае.</summary>
    public string? SkippedVersion { get; set; }

    /// <summary>Когда последний раз ходили за релизом (UTC). Бережём чужой сервис и свой старт:
    /// приложение перезапускается часто, «раз за запуск» лупило бы по GitHub без нужды.</summary>
    public DateTime? LastUpdateCheckUtc { get; set; }

    /// <summary>
    /// «В дорогу»: временный оверрайд «зарядить до 100%» поверх «беречь ~80%» (ChargeCare).
    /// Держит TrayApp: при включении заряжаем до 100%, по достижении 100% — OSD (+звук),
    /// при отключении зарядника режим сам сбрасывается (следующее подключение — снова 80%).
    /// Имеет смысл только при ChargeCare=true; при постоянном 100% кнопка неактивна.
    /// </summary>
    public bool TravelMode { get; set; } = false;

    /// <summary>
    /// До скольких % заряжает «В дорогу» (XIC-113, issue #117): 100 либо пресет выше порога
    /// «беречь» (с «беречь 60%» можно взять в дорогу 80%, не насилуя батарею полным зарядом).
    /// Дефолт 100 = прежнее поведение, старые config.json мигрируются сами. Невалидное или не
    /// выше порога «беречь» значение гасится к 100 на месте — см. <see cref="TravelPercent"/>.
    /// </summary>
    public int TravelLimitPercent { get; set; } = 100;

    /// <summary>Проигрывать джингл при достижении 100% в режиме «В дорогу».</summary>
    public bool TravelSound { get; set; } = true;

    /// <summary>Джингл при переключении «В дорогу» с клавиши на заблокированном экране
    /// (OSD под локскрином не виден — «слепая» обратная связь, XIC-11).</summary>
    public bool TravelLockSound { get; set; } = true;

    /// <summary>Toast-уведомление при переключении «В дорогу» на заблокированном экране.
    /// Показ содержимого на локскрине управляется настройками уведомлений Windows.</summary>
    public bool TravelLockToast { get; set; } = true;

    /// <summary>Свой WAV для звука готовности «В дорогу» (поддерживаются `%ПЕРЕМЕННЫЕ%`).
    /// Пусто или файл не найден → встроенный джингл. Только WAV/PCM. Правится в config.json.</summary>
    public string? TravelSoundFile { get; set; }

    /// <summary>Показывать мощность подключённого адаптера (Вт) в OSD при подключении зарядки.
    /// Мощность сообщают только PD-адаптеры; обычный USB/не-PD → 0 (в OSD не дописывается).
    /// Читается driver-free через MIFS (та же группа, что защита заряда).</summary>
    public bool ChargerWattsOsd { get; set; } = true;

    /// <summary>Порог «слабого зарядника», Вт: подключён PD-БП мощностью в диапазоне (0; порог) →
    /// OSD с иконкой-предупреждением, что заряд будет медленным. 0 — предупреждение выключено.</summary>
    public int WeakChargerWatts { get; set; } = 60;

    /// <summary>
    /// Восстанавливать выбранный режим производительности после перезагрузки.
    /// Пока выключено — режим в конфиг не пишется (не тратим ресурс SSD на каждое переключение).
    /// </summary>
    public bool RestoreMode { get; set; } = false;

    /// <summary>
    /// Режим, применяемый при старте (когда RestoreMode = true). Обновляется при каждой смене
    /// режима, пока опция включена. При выключении опции не удаляется и не обновляется — при
    /// повторном включении всё вернётся как было до отключения.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PerfMode? StartPerfMode { get; set; }

    /// <summary>
    /// Принудительный режим при каждой загрузке — задаётся только правкой config.json. Работает
    /// лишь когда RestoreMode = false: каждый старт включается этот режим, с какого бы ни выключились.
    /// Значения: "Quiet", "Turbo", "FullSpeed", "Auto", "Eco". Убрать — null или удалить строку.
    /// Если режим сейчас недоступен (напр. Full-speed на батарее) — включится Auto.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PerfMode? ForceStartMode { get; set; }

    /// <summary>
    /// «Профили питания»: при подключении сети применяется AcPerfMode, при переходе на батарею —
    /// BatteryPerfMode; яркость экрана запоминается и восстанавливается отдельно для каждого
    /// состояния (RememberBrightness). Взаимоисключающе с RestoreMode/ForceStartMode — на старте
    /// и при каждой смене питания режим задаёт именно этот профиль. Держит PowerProfileGuard.
    /// </summary>
    public bool PowerProfiles { get; set; } = false;

    /// <summary>Режим при питании от сети; null — «не менять». Выбирается в меню.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PerfMode? AcPerfMode { get; set; }

    /// <summary>Режим при питании от батареи; null — «не менять». Выбирается в меню.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PerfMode? BatteryPerfMode { get; set; }

    /// <summary>Запоминать и восстанавливать яркость экрана отдельно для сети и батареи.
    /// Самостоятельная опция (вкладка «Экран»): работает и без «Профилей питания» — держит её
    /// PowerProfileGuard независимо. По умолчанию выкл: утилита перебивает яркость Windows
    /// только по явному выбору пользователя.</summary>
    public bool RememberBrightness { get; set; } = false;

    /// <summary>Края тачпада работают как ползунки: слева яркость, справа громкость (XIC-61).
    /// Курсорное движение в полосах гасится штатными curtain-зонами Windows, сам жест читается
    /// через Raw Input. Требует Precision Touchpad; выключено по умолчанию.</summary>
    public bool TouchpadEdgeSliders { get; set; } = false;

    /// <summary>Свой индикатор уровня для краёв тачпада (XIC-97): одна плашка в стиле Windows и
    /// для яркости, и для громкости (громкость тогда пишется через Core Audio, без клавиш).
    /// Выключено — громкость клавишами с окном Windows, яркость без индикатора.</summary>
    public bool TouchpadEdgeLevelOsd { get; set; } = true;

    /// <summary>Ширина краевой полосы, мм. Потолок не косметический: измерено, что заведомо
    /// большое значение PTP-маппер игнорирует вовсе и зона просто не работает.</summary>
    public int TouchpadEdgeWidthMm { get; set; } = SystemIntegration.TouchpadEdgeSliders.DefaultWidthMm;

    /// <summary>Чувствительность краевых ползунков: сколько проходов вдоль края нужно, чтобы
    /// пройти шкалу целиком. Один — резко, три — плавно. Яркость и громкость идут по этой
    /// величине в ногу; до неё они расходились в 2,5 раза (шаг громкости Windows — 2%).</summary>
    public int TouchpadEdgeSwipesPerRange { get; set; } = 2;

    /// <summary>Поменять края местами: слева громкость, справа яркость.</summary>
    public bool TouchpadEdgeSwap { get; set; } = false;

    /// <summary>Короткий щелчок мотора тачпада на шаге краевого ползунка (XIC-73) — как в
    /// Xiaomi PC Manager. Работает только там, где есть вендорский канал тачпада; включено по
    /// умолчанию, потому что без отклика непонятно, поймался ли жест.</summary>
    public bool TouchpadEdgeHaptics { get; set; } = true;

    /// <summary>Не чаще одного щелчка за столько мс (только правкой config.json, 50–500).
    /// 50 — каждая порция шагов: чаще не бывает, ползунок применяет шаги раз в 50 мс.
    /// PC Manager держит 250, но так щелчки отстают от пальца и ощущаются странно.</summary>
    public int TouchpadEdgeHapticsMs { get; set; } = 50;

    /// <summary>Действие на сильное нажатие тачпада (XIC-78) — те же значения, что у клавиш
    /// (*Action), плюс "screenshot". "none" — фича выключена (по умолчанию).</summary>
    public string? TouchpadHeavyPressAction { get; set; } = "none";

    /// <summary>Команда для действия "launch" (путь + аргументы), как у клавиш.</summary>
    public string? TouchpadHeavyPressCommand { get; set; }

    /// <summary>
    /// Отладка: читать температуру из ACPI-термозоны, даже если Intel DPTF доступен (XIC-41).
    /// Только правкой config.json — на Intel-машине путь фолбэка иначе не прогнать, он работает
    /// лишь там, где DPTF нет вовсе. На TM2424 зона отдаёт заглушку (27,9 °C при 73 °C на
    /// доменах), поэтому заведомо неправдоподобное число здесь — признак, что путь исполнился.
    /// </summary>
    public bool ForceAcpiTemperature { get; set; } = false;

    /// <summary>
    /// Какой домен Intel DPTF показывать как температуру в «Мониторе» и индикаторе трея (XIC-105):
    /// номер — хвост InstanceName (`…_7` → 7). null — самый горячий узел, прежнее поведение. Имён у
    /// доменов нет, и на части моделей (TM2409) самый горячий — не ядро, поэтому выбор за человеком
    /// (Настройки → Общие). Домен пропал или отдаёт ноль — откат к максимуму, не к прочерку.
    /// </summary>
    public int? TemperatureDomain { get; set; }

    /// <summary>
    /// Ограничивать яркость экрана (XIC-29, бережёт OLED от выгорания): выше лимита яркость
    /// плавно сводится обратно. Заблокировать сам ползунок Windows невозможно — только вернуть
    /// после факта, о чём честно сказано в описании настройки. Держит BrightnessCapGuard.
    /// </summary>
    public bool BrightnessCapEnabled { get; set; } = false;

    /// <summary>Лимит яркости (%) при питании от сети.</summary>
    public int BrightnessCapAc { get; set; } = 80;

    /// <summary>Лимит яркости (%) при питании от батареи.</summary>
    public int BrightnessCapBattery { get; set; } = 60;

    // Тайминги лимита яркости — только правкой config.json (в UI не выносим, дефолты согласованы
    // в XIC-29). Кривые значения клэмпит BrightnessCapGuard при чтении.

    /// <summary>Длительность плавного хода яркости на весь путь, мс: интервал шага = длительность /
    /// дельта, поэтому спуск 100→70 и 75→70 занимает одинаковое время. Дефолт 10 с.</summary>
    public int BrightnessRampMs { get; set; } = 10_000;

    /// <summary>Интервал между шагами схождения к лимиту. Дефолт 1 мин.</summary>
    public int BrightnessConvergeMs { get; set; } = 60_000;

    /// <summary>Пауза после повторного подъёма яркости пользователем («мне правда нужно ярче»), минут.
    /// Сбрасывается блокировкой, сном, сменой питания и перезапуском. Дефолт 2 часа.</summary>
    public int BrightnessBackoffMin { get; set; } = 120;

    /// <summary>Делитель разрыва при схождении: за шаг сокращаем (яркость − лимит) во столько раз.</summary>
    public int BrightnessGapDivisor { get; set; } = 2;

    /// <summary>Порог схождения, %: если до лимита осталось не больше — доводим сразу
    /// (иначе гонялись бы за половинками бесконечно).</summary>
    public int BrightnessSnapPercent { get; set; } = 2;

    /// <summary>
    /// Авто-яркость по датчику освещённости (XIC-30): экран следует за светом по обучаемой
    /// кривой AutoBrightnessPoints. Взаимоисключается с RememberBrightness (кривая заменяет
    /// слоты). Требует датчика и выключенной адаптивной яркости Windows. Держит
    /// AutoBrightnessGuard.
    /// </summary>
    public bool AutoBrightness { get; set; }

    /// <summary>Якорные точки кривой lux → % при питании от сети (обучаются правками
    /// пользователя; при первом включении сеются дефолтом из BrightnessCurve.DefaultPoints).
    /// Кривых две — от сети и от батареи: комфортная яркость в одних и тех же люксах
    /// у розетки и в дороге разная. Не редактировать руками без нужды.</summary>
    public List<BrightnessPoint> AutoBrightnessPointsAc { get; set; } = [];

    /// <summary>Якорные точки кривой lux → % при питании от батареи.</summary>
    public List<BrightnessPoint> AutoBrightnessPointsBattery { get; set; } = [];

    // Тонкие настройки авто-яркости — только правкой config.json.

    /// <summary>Мёртвая зона, %: не трогаем яркость, если предсказание отличается меньше.</summary>
    public int AutoBrightnessDeadband { get; set; } = 5;

    /// <summary>Стабилизация света, мс: реагируем, когда освещённость устоялась. Дефолт 2 с.</summary>
    public int AutoBrightnessSettleMs { get; set; } = 2000;

    /// <summary>«Период раздумья» ручной правки, мс: пользователь докрутил и остановился —
    /// значение становится обучающей точкой. Дефолт 5 с.</summary>
    public int AutoBrightnessLearnMs { get; set; } = 5000;

    /// <summary>Гистерезис значимости света в лог-шкале (0.1 ≈ ±26% люксов).</summary>
    public double AutoBrightnessHysteresis { get; set; } = 0.1;

    /// <summary>«Инерция» датчика, сек (есть в UI): решения принимаются по медиане люксов за это
    /// окно — случайный блик её не сдвигает. 0 — фильтр выключен (мгновенные значения).</summary>
    public int AutoBrightnessMedianSec { get; set; } = 10;

    /// <summary>Доля новой правки при УТОЧНЯЮЩЕМ обучении (XIC-32): 0.5 — кривая встаёт посередине
    /// между прежним мнением и новым, 1 — как раньше, буквально по последней правке.</summary>
    public double AutoBrightnessLearnBlend { get; set; } = 0.5;

    /// <summary>До какой разницы (%) правка считается уточняющей и сглаживается; крупнее —
    /// осознанная смена, запоминается точно. Дефолт 10 = шаг клавиш яркости Windows.</summary>
    public int AutoBrightnessFineStep { get; set; } = 10;

    /// <summary>Обучение кривой по правкам (XIC-37, тумблер на вкладке «Экран»). false —
    /// кривая заморожена и становится авторитетом: правка яркости — временное отклонение,
    /// дальше действует «возврат к выученному» (см. AutoBrightnessRevert).</summary>
    public bool AutoBrightnessLearning { get; set; } = true;

    /// <summary>Возврат к выученному при выключенном обучении (комбо на вкладке «Экран»):
    /// null — всегда (мягкое схождение к кривой, механика лимита XIC-29), "battery" — только
    /// на батарее (от сети правка живёт до смены света), "off" — не возвращать вовсе.</summary>
    public string? AutoBrightnessRevert { get; set; }

    /// <summary>Интервал шагов схождения к выученному, мс (только config.json). За шаг разрыв
    /// сокращается в BrightnessGapDivisor раз (делитель и порог доводки — общие с лимитом).</summary>
    public int AutoBrightnessRevertMs { get; set; } = 60_000;

    /// <summary>Пауза после «пользователь настоял» (повторная правка после нашего шага), минут
    /// (только config.json). Сбрасывается блокировкой, сном и сменой питания.</summary>
    public int AutoBrightnessRevertBackoffMin { get; set; } = 120;

    /// <summary>Диагностика датчика освещённости (только config.json, XIC-76): сырой поток
    /// люксов с метками времени, источником (опрос/событие) и отметками сна — в als-trace.txt
    /// рядом с log.txt. Читается на лету, но файл конфига перечитывается только при запуске.</summary>
    public bool AlsTrace { get; set; }

    /// <summary>Запомненная яркость экрана (0–100) от сети; null — ещё не запомнена.</summary>
    public int? AcBrightness { get; set; }

    /// <summary>Запомненная яркость экрана (0–100) от батареи; null — ещё не запомнена.</summary>
    public int? BatteryBrightness { get; set; }

    /// <summary>
    /// Режимы, убранные из меню, панели и цикла Mi-кнопки. Настраивается в
    /// Настройки → Производительность; правится и руками. Минимум два режима остаются видимыми
    /// всегда — набор, из которого нечего выбирать, бессмысленен, поэтому лишнее скрытие
    /// игнорируется (см. <see cref="ModeVisibility"/>).
    ///
    /// null — конфиг ещё не мигрирован со старых <c>EcoMode</c>/<c>FullSpeedMode</c>.
    ///
    /// Устаревшее с XIC-65: видимость разрезана по источнику питания, см.
    /// <see cref="HiddenModesBySource"/>. Поле читается только для миграции.
    /// </summary>
    public List<PerfMode>? HiddenModes { get; set; }

    /// <summary>
    /// Режимы, убранные из меню и панели, ОТДЕЛЬНО для сети и для батареи («ac»/«battery» —
    /// те же ключи, что у <see cref="RejectedModes"/>, см. <see cref="ModeLearning"/>).
    ///
    /// Разрез по питанию просил тестер: от сети нужны «Тихий/Авто/Полная мощность», от
    /// батареи — «Эко/Авто/Турбо», и держать в панели то, что в текущем состоянии всё равно
    /// не выберешь, незачем. Ключи строковые ради того же, ради чего у выученных отказов:
    /// третий вид питания добавится без ломки формата.
    ///
    /// Живёт рядом с <see cref="RejectedModes"/> намеренно — это два разных смысла одного
    /// вопроса «что показывать»: «железо отвергло» (факт) и «человек спрятал» (намерение).
    /// Намерение главнее: спрятанное не показываем, даже если прошивка режим принимает.
    /// </summary>
    public Dictionary<string, List<PerfMode>>? HiddenModesBySource { get; set; }

    /// <summary>
    /// Режимы, которые прошивка ЯВНО отвергла, по источникам питания («ac»/«battery», см.
    /// <see cref="ModeLearning"/>). Заполняется само по ходу работы: отвергнут на обоих —
    /// режим убирается из видимых, вернуть его можно тумблером. Чистить руками не нужно.
    /// </summary>
    public Dictionary<string, List<PerfMode>>? RejectedModes { get; set; }

    /// <summary>Версия BIOS, при которой выучены <see cref="RejectedModes"/>: обновление
    /// прошивки может добавить режимы, и старые отказы тогда забываются сами.</summary>
    public string? RejectedModesBios { get; set; }

    /// <summary>Устаревшее: показывать Эко. Переносится в <see cref="HiddenModes"/>.</summary>
    public bool EcoMode { get; set; } = true;

    /// <summary>Устаревшее: показывать «Полную мощность». Переносится в <see cref="HiddenModes"/>.</summary>
    public bool FullSpeedMode { get; set; } = true;

    /// <summary>
    /// «Режим совы» как фича: показывать ячейку в панели и пункт меню.
    /// false — скрыть полностью (и выключить активный режим при старте).
    /// </summary>
    public bool OwlMode { get; set; } = true;

    /// <summary>
    /// «Управление частотой экрана» как фича: пункт меню, ячейка панели и вкладка «Экран»
    /// в настройках. false — прошивку/экран не трогаем совсем (авто-герцовка не применяется),
    /// вся ветка скрыта из UI (как OwlMode у совы) — для тех, кому герцовка не нужна.
    /// </summary>
    public bool RefreshRateFeature { get; set; } = true;

    /// <summary>
    /// Авто-герцовка: при подключении зарядки экран переводится на AcRefreshRate Гц,
    /// при отключении — на BatteryRefreshRate. Переключается в меню трея и в панели.
    /// </summary>
    public bool AutoRefreshRate { get; set; } = false;

    /// <summary>
    /// Удерживать частоту: возвращать заданную, если режим экрана сменил кто-то извне
    /// (параметры Windows, чужая утилита, драйвер после сброса). Работает поверх
    /// <see cref="AutoRefreshRate"/> — без него возвращать нечего. По умолчанию выключено:
    /// это реакция на чужие действия, включать её за пользователя не станем.
    /// </summary>
    public bool HoldRefreshRate { get; set; } = false;

    /// <summary>Частота экрана (Гц) от сети. Настраивается только правкой config.json.</summary>
    public int AcRefreshRate { get; set; } = 120;

    /// <summary>Частота экрана (Гц) от батареи. Настраивается только правкой config.json.</summary>
    public int BatteryRefreshRate { get; set; } = 60;

    /// <summary>
    /// Какие частоты участвуют в переборе по клавише (действие «hz»). Пусто или null — все,
    /// что отдаёт панель: так было до появления настройки, и так остаётся по умолчанию.
    ///
    /// Смысл в том, что панель отдаёт все свои режимы подряд (48/60/75/100/120), а нужны
    /// человеку обычно два-три: каждый лишний шаг — реальная смена видеорежима с чёрным кадром.
    /// </summary>
    public List<int>? CycleRefreshRates { get; set; }

    /// <summary>Режим «Не спать» активен: сна нет; крышка на AC — «ничего не делать»;
    /// экран не гаснет, если не задан <see cref="OwlIgnoreDisplay"/>.</summary>
    public bool Awake { get; set; } = false;

    /// <summary>
    /// «Сова не трогает монитор»: с true режим держит бодрой только систему, а экран гаснет по
    /// обычному таймауту схемы питания (не выставляем `ES_DISPLAY_REQUIRED`). Для сценария
    /// «комп не должен уснуть ради удалённого доступа» — матрица там горит впустую.
    /// Дефолт false = прежнее поведение, экран удерживается: поведение существующих установок
    /// не меняется, пока поле не добавят в config.json руками. Крышку опция не затрагивает —
    /// закрытая крышка на сети всё так же не усыпляет. Медиаплееры просят `ES_DISPLAY_REQUIRED`
    /// сами, поэтому фильмы не прерываются и с true. Применяется при следующем включении совы.
    /// </summary>
    public bool OwlIgnoreDisplay { get; set; } = false;

    /// <summary>Исходное действие крышки (AC) до включения «Не спать» — для восстановления, в т.ч. после сбоя.</summary>
    public int? AwakeSavedLidAc { get; set; }

    /// <summary>Схема питания, в которой меняли действие крышки (XIC-82): возвращать надо туда,
    /// а не в ту, что активна на момент выключения — схему могли сменить, пока сова включена.
    /// null — запись от версии до XIC-82: возвращаем в активную, как раньше.</summary>
    public Guid? AwakeSavedLidScheme { get; set; }

    /// <summary>Тип запуска служб Xiaomi до нажатия «Отключить» на вкладке «Драйверы» (XIC-87):
    /// имя службы → Auto / DelayedAuto / Manual, его возвращает «Включить». Нет записи — не
    /// отключали нашей кнопкой; тогда «Включить» ставит Auto, как у предустановки.</summary>
    public Dictionary<string, string>? OemServiceStartTypes { get; set; }

    /// <summary>Менять режим питания Windows вместе с режимом ноутбука (XIC-96): Эко/Тихий →
    /// эффективность, Авто/Баланс → сбалансированный, Турбо/Полная → производительность. Пока
    /// работает служба Xiaomi MiDeviceService, не пишем — она делает то же сама.</summary>
    public bool PowerModeSync { get; set; } = false;

    /// <summary>Что из режима питания Windows записали мы, по источнику (<c>ac</c>/<c>battery</c> →
    /// GUID overlay). Выключая <see cref="PowerModeSync"/>, откатываем только это — и после
    /// перезапуска тоже (XIC-101). «Сбалансированный» не храним; null — ничего нашего не стоит.</summary>
    public Dictionary<string, Guid>? PowerOverlayWritten { get; set; }

    /// <summary>Позиция окна «Монитор» (виджет перетаскивается мышью); null — по центру.</summary>
    public int? MonitorX { get; set; }
    public int? MonitorY { get; set; }

    /// <summary>
    /// Вид виджета «Монитор»: null/"full" — полный с графиками, "mini" — три индикатора
    /// Power/CPU/RAM в строку без графиков, "power" — только ватты. Переключается кнопкой
    /// в самом виджете или двойным кликом по нему; выбор сохраняется автоматически.
    /// </summary>
    public string? MonitorView { get; set; }

    /// <summary>Какую метрику показывать в самом компактном виде («только число»): "power"
    /// (по умолчанию), "cpu", "gpu", "ram", "temp" — тот же список, что у индикатора в трее.
    /// Настройка своя: трей и виджет часто держат открытыми вместе, и показывать в них одно
    /// и то же бессмысленно. Выбирается правой кнопкой по виджету (XIC-70).</summary>
    public string? MonitorCompactMetric { get; set; }

    // ---- Индикатор в трее (XIC-35) ----

    /// <summary>Второй значок в трее с числом выбранной метрики (как TrafficMonitor).
    /// По умолчанию выключено; выключено = не создаётся ни значок, ни таймер, ни
    /// источники данных — ноль дополнительной нагрузки на систему.</summary>
    public bool TrayMetricEnabled { get; set; }

    /// <summary>Метрика на значке: "power" (Вт с датчика батареи), "cpu", "gpu", "ram",
    /// "temp". null/неизвестное → power. Одновременно показывается одна.</summary>
    public string? TrayMetricKind { get; set; }

    /// <summary>Период обновления значка, сек (в UI пресеты 1/2/5/10; правкой config.json —
    /// любое, приводится к 1..60).</summary>
    public int TrayMetricPeriodSec { get; set; } = 2;

    // ---- Тайминги (мс) ----
    // Правятся только в config.json (UI нет); применяются при следующем запуске.
    // Дефолты = историческим константам; при чтении клэмпятся снизу, чтобы кривое
    // значение не сломало жест / не сделало OSD мгновенным.

    /// <summary>Порог «долгого» нажатия Mi-кнопки (открывает панель). Дефолт 400 мс.</summary>
    public int MiHoldMs { get; set; } = 400;

    /// <summary>Окно ожидания второго клика Mi-кнопки. Дефолт 300 мс.</summary>
    public int MiDoubleClickMs { get; set; } = 300;

    /// <summary>Сколько OSD висит до затухания. Дефолт 2800 мс («Авто»-режим — на 600 мс дольше).</summary>
    public int OsdDurationMs { get; set; } = 2800;

    /// <summary>Прозрачность OSD, % (XIC-98): 0 — непрозрачная карточка (по умолчанию), до 80.
    /// Правленное руками зажимается в 0..80 при применении (<see cref="Ui.OsdOpacity"/>).</summary>
    public int OsdTransparencyPercent { get; set; } = 0;

    /// <summary>
    /// Где на экране показывать OSD. <see cref="Ui.OsdPosition.Center"/> — как было всегда:
    /// по центру ширины, чуть ниже середины по высоте. Остальные восемь позиций прижимают
    /// карточку к краю рабочей области с отступом.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Ui.OsdPosition OsdPosition { get; set; } = Ui.OsdPosition.Center;

    /// <summary>
    /// Уведомления клавиш-фиксаторов, которые показывать НЕ надо (Caps Lock, Num Lock,
    /// Fn-Lock, блокировка клавиши Windows). Пустой список — показываем все, как раньше.
    ///
    /// Список скрытых, а не показываемых: новый фиксатор, если такой появится, по умолчанию
    /// виден, и старый конфиг его не прячет молча.
    /// </summary>
    public List<Ui.LockOsd> HiddenLockOsd { get; set; } = [];

    // ---- Действия клавиш ----
    // На каждый слот — своё действие из общего списка: "modes" (цикл режимов), "charge"
    // (заряд 80/100), "panel" (быстрая панель), "owl", "monitor", "travel",
    // "touchpad", "touchscreen", "autobright" (авто-яркость, только при датчике освещённости),
    // "projection" (Win+P), "settings" (Параметры Windows), "copilot" (Win+C), "play"/"next"/"prev"/"stop"
    // (мультимедиа), "calc" (калькулятор), "launch" (команда из соответствующего *Command),
    // "none". null → дефолт слота (см. MigrateKeyActions).

    /// <summary>Одиночный клик Mi-кнопки (дефолт "modes").</summary>
    public string? MiClickAction { get; set; }

    /// <summary>Двойной клик Mi-кнопки (дефолт "charge"). "none" — жест отключён,
    /// одиночный клик срабатывает мгновенно (без окна ожидания ~300 мс).</summary>
    public string? MiDoubleAction { get; set; }

    /// <summary>Удержание Mi-кнопки (дефолт "panel" — прежнее зашитое поведение). "none" —
    /// жест отключён, долгое нажатие отрабатывает обычным кликом.</summary>
    public string? MiHoldAction { get; set; }

    /// <summary>Клавиша «настройки» (шестерёнка), дефолт "charge". При открытой панели — всегда заряд.</summary>
    public string? SettingsKeyAction { get; set; }

    /// <summary>AI-клавиша (дефолт "copilot").</summary>
    public string? AiKeyAction { get; set; }

    /// <summary>Клавиша «проекция» (дефолт "projection").</summary>
    public string? ProjKeyAction { get; set; }

    /// <summary>Клавиша Copilot на клавиатурах, где она есть (Windows шлёт Win+Shift+F23, XIC-89).
    /// null/"none" — не перехватываем: клавиша работает как задумала Windows, хука клавиатуры нет.</summary>
    public string? CopilotKeyAction { get; set; }

    /// <summary>
    /// Переопределение кодов клавиш прошивки (XIC-38) — для моделей, где они отличаются от
    /// TM2424. Поддерживаются именованные слоты полного OEM-диспетчера: Mi down/up,
    /// projection, screenshot, taskView, settings, AI down/up, mic, backlight,
    /// touchpad state/toggle, Fn/Caps/Num Lock, performance, calculator, lowPower,
    /// refreshRate, winKeyLock и cameraPrivacy; значение — код в виде <c>"0x18"</c> (как в
    /// журнале: «Key: необработанное событие code=0x18») или десятичное число. Пример:
    /// <code>"KeyCodes": { "miDown": "0x18", "miUp": "0x19" }</code>
    /// Применяется при следующем запуске. Незнакомый слот и неразборчивый код игнорируются
    /// молча — кривая правка не должна отбирать рабочие клавиши. Подробности — docs/07-keymap.md.
    /// </summary>
    [JsonConverter(typeof(LenientStringMapConverter))]
    public Dictionary<string, string>? KeyCodes { get; set; }

    /// <summary>Команды для действия "launch": путь к exe/файлу/URL + аргументы
    /// (поддерживаются %ПЕРЕМЕННЫЕ%; путь с пробелами — в кавычках).</summary>
    public string? MiClickCommand { get; set; }
    public string? MiDoubleCommand { get; set; }
    public string? MiHoldCommand { get; set; }
    public string? SettingsKeyCommand { get; set; }
    public string? AiKeyCommand { get; set; }
    public string? ProjKeyCommand { get; set; }
    public string? CopilotKeyCommand { get; set; }

    /// <summary>
    /// «Управление тачпадом» как фича: ячейка в панели и действие для клавиш.
    /// false — ячейка скрыта, действие «touchpad» не срабатывает (как OwlMode у совы).
    /// </summary>
    public bool TouchpadFeature { get; set; } = true;

    /// <summary>ID узла тачпада — запоминается автоматически при первом обнаружении.
    /// Нужен, чтобы включить тачпад обратно после перезапуска приложения: у выключенного
    /// тачпада HID-коллекции исчезают из системы и найти его иначе нечем. Не редактировать.</summary>
    public string? TouchpadDeviceId { get; set; }

    /// <summary>Тачпад отключён персистентным путём (мягкое отключение не сработало —
    /// фолбэк через SetupAPI, переживает перезагрузку). Это БУХГАЛТЕРИЯ («гасили мы»), а не
    /// намерение: включать ли обратно на старте, решает <see cref="TouchpadKeepOff"/>.
    /// Ставится/снимается автоматически.</summary>
    public bool TouchpadPersistOff { get; set; }

    /// <summary>Тачпад погашен НАМИ мягким путём — до перезагрузки. Тоже бухгалтерия: после
    /// перезагрузки устройство возвращается само, и только по этой отметке видно, что гасить
    /// его снова — наше дело, если стоит <see cref="TouchpadKeepOff"/> (XIC-79).
    /// Ставится/снимается автоматически.</summary>
    public bool TouchpadSoftOff { get; set; }

    /// <summary>Оставлять тачпад выключенным между перезагрузками (XIC-53). По умолчанию
    /// false — прежнее поведение «выключение до перезагрузки».</summary>
    public bool TouchpadKeepOff { get; set; }

    /// <summary>
    /// Мёртвая зона у нижнего края тачпада: гасит НАЧАЛО касания в полосе (защита от лежащей
    /// ладони). Жест, начатый выше и вошедший в зону, продолжает работать; нажатие в зоне
    /// тоже срабатывает — проверено вживую, см. XIC-24. По умолчанию выключено: опция пишет
    /// машинную настройку Windows (HKLM), включать её за пользователя не станем.
    /// </summary>
    public bool TouchpadDeadZone { get; set; }

    /// <summary>Высота мёртвой зоны в миллиметрах. В UI — пресеты 8/10/12/15/20; правкой
    /// config.json можно задать своё (значение приводится к 1..40 мм).</summary>
    public int TouchpadDeadZoneMm { get; set; } = 12;

    /// <summary>
    /// «Управление сенсорным экраном» как фича: ячейка в панели и действие для клавиш.
    /// false — ячейка скрыта, действие «touchscreen» не срабатывает (как OwlMode у совы).
    /// </summary>
    public bool TouchscreenFeature { get; set; } = true;

    /// <summary>ID узла сенсорного экрана — запоминается автоматически при первом обнаружении.
    /// Нужен, чтобы включить экран обратно после перезапуска приложения: у выключенного
    /// экрана HID-коллекции исчезают из системы и найти его иначе нечем. Не редактировать.</summary>
    public string? TouchscreenDeviceId { get; set; }

    /// <summary>Сенсорный экран отключён персистентным путём (мягкое отключение не сработало —
    /// фолбэк через SetupAPI, переживает перезагрузку). Это БУХГАЛТЕРИЯ («гасили мы»), а не
    /// намерение: включать ли обратно на старте, решает <see cref="TouchscreenKeepOff"/>.
    /// Ставится/снимается автоматически.</summary>
    public bool TouchscreenPersistOff { get; set; }

    /// <summary>Сенсорный экран погашен НАМИ мягким путём — до перезагрузки. Тоже
    /// бухгалтерия: после перезагрузки устройство возвращается само, и только по этой отметке
    /// видно, что гасить его снова — наше дело, если стоит <see cref="TouchscreenKeepOff"/>
    /// (XIC-79). Ставится/снимается автоматически.</summary>
    public bool TouchscreenSoftOff { get; set; }

    /// <summary>
    /// Оставлять сенсорный экран выключенным между перезагрузками (XIC-53, issue #39).
    /// Человек, которому тачскрин не нужен вовсе, гасил его Диспетчером устройств — а мы
    /// включали обратно на каждом старте, потому что «выключено» у нас всегда означало
    /// «до перезагрузки». По умолчанию false: прежнее поведение никому не ломаем.
    /// </summary>
    public bool TouchscreenKeepOff { get; set; }

    // ---- Устаревшие поля клавиш (до v0.8) — читаются только для миграции ----

    /// <summary>Устаревшее: см. SettingsKeyAction. "charge"/"settings".</summary>
    public string? SettingsKey { get; set; }

    /// <summary>Устаревшее: см. MiClickAction/MiDoubleAction. "modes"/"charge".</summary>
    public string? MiShortPress { get; set; }

    /// <summary>Устаревшее: см. MiDoubleAction ("none" = выключен).</summary>
    public bool MiDoubleClick { get; set; } = true;

    /// <summary>Устаревшее: см. AiKeyAction="launch" + AiKeyCommand.</summary>
    public string? AiKeyProgram { get; set; }

    /// <summary>Устаревшее: аргументы для AiKeyProgram.</summary>
    public string? AiKeyArgs { get; set; }

    // Persistence живёт за IConfigStore (JsonConfigStore); ссылку ставит store при Load.
    // Поле (не свойство) — System.Text.Json игнорирует поля при (де)сериализации.
    internal IConfigStore? Store;

    /// <summary>
    /// Заполнить пустые действия клавиш дефолтами, перенеся старые опции (MiShortPress,
    /// MiDoubleClick, SettingsKey, AiKeyProgram/Args). На диск не пишем — сохранится при
    /// следующем изменении настроек. Публично для инструментов предпросмотра.
    /// </summary>
    public void MigrateKeyActions()
    {
        MigrateModeVisibility();

        const string Charge = "charge";
        if (MiClickAction is null)
        {
            bool chargeFirst = string.Equals(MiShortPress, Charge, StringComparison.OrdinalIgnoreCase);
            MiClickAction = chargeFirst ? Charge : "modes";
            MiDoubleAction ??= !MiDoubleClick ? "none" : (chargeFirst ? "modes" : Charge);
        }
        MiDoubleAction ??= Charge;
        // до XIC-28 удержание было зашито на панель — старые конфиги ведут себя как прежде
        MiHoldAction ??= "panel";
        SettingsKeyAction ??= string.Equals(SettingsKey, "settings", StringComparison.OrdinalIgnoreCase)
            ? "settings" : Charge;
        if (AiKeyAction is null)
        {
            if (!string.IsNullOrWhiteSpace(AiKeyProgram))
            {
                // путь с пробелами берём в кавычки — AiKeyCommand хранит команду одной строкой
                var p = AiKeyProgram.Trim();
                var cmd = p.Contains(' ') ? $"\"{p}\"" : p;
                if (!string.IsNullOrWhiteSpace(AiKeyArgs)) cmd += " " + AiKeyArgs.Trim();
                AiKeyAction = "launch";
                AiKeyCommand ??= cmd;
            }
            else AiKeyAction = "copilot";
        }
        ProjKeyAction ??= "projection";
    }

    /// <summary>Сохранить через привязанный store. Без store (голый POCO в тестах) — no-op.</summary>
    public void Save() => Store?.Save(this);

    /// <summary>Валидный порог «беречь», % — клэмп руками-правленного <see cref="CareLimitPercent"/>
    /// к поддержанному пресету (неизвестное значение → дефолт 80).</summary>
    public int CarePercent() =>
        Mifs.ChargeCodeForPercent(CareLimitPercent) is null ? Mifs.ChargeThresholdPercent : CareLimitPercent;

    /// <summary>Валидная цель «В дорогу», %: <see cref="TravelLimitPercent"/>, если прошивка такой
    /// уровень знает и он выше порога «беречь», иначе 100 (порог «беречь» мог вырасти после выбора).</summary>
    public int TravelPercent() => IsTravelChoice(TravelLimitPercent, CarePercent()) ? TravelLimitPercent : 100;

    /// <summary>Какой порог положено держать прошивке: «В дорогу» → его цель, «беречь» → X%, иначе 100.</summary>
    public int ChargeTargetPercent() =>
        !ChargeCare ? 100 : TravelMode ? TravelPercent() : CarePercent();

    /// <summary>Варианты «В дорогу» при пороге «беречь» <paramref name="care"/>: 100 и пресеты выше него, по убыванию.</summary>
    public static int[] TravelChoices(int care) =>
        [100, .. Mifs.ChargeCarePresets.Where(p => p > care).OrderByDescending(p => p)];

    /// <summary>Годится ли <paramref name="percent"/> целью «В дорогу» при пороге «беречь» <paramref name="care"/>.</summary>
    public static bool IsTravelChoice(int percent, int care) =>
        percent == 100 || (Mifs.ChargeCodeForPercent(percent) is not null && percent > care);

    /// <summary>
    /// Перенос старых тумблеров видимости (EcoMode/FullSpeedMode) в <see cref="HiddenModes"/>.
    /// Человек, скрывший Эко год назад, не должен увидеть его снова после обновления.
    ///
    /// Balance по умолчанию скрыт: на TM2424 прошивка его не принимает, и показывать всем
    /// ячейку, которая честно ответит «не сработало», — плохой дефолт. Владельцы моделей, где
    /// он работает (TM2113), включают его одним тумблером. Когда появится автоопределение
    /// набора (XIC-44), дефолт станет неважен.
    /// </summary>
    private void MigrateModeVisibility()
    {
        // XIC-65: общий список разъезжается на два — по источникам питания. Скрытое раньше
        // остаётся скрытым и от сети, и от батареи: человек прятал режим вообще, а не
        // «при питании от розетки», и внезапно вернувшаяся ячейка выглядела бы поломкой.
        if (HiddenModesBySource is null)
            HiddenModesBySource = ModeVisibility.Split(HiddenModes);

        if (HiddenModes is not null) return;

        HiddenModes = [];
        if (!EcoMode) HiddenModes.Add(PerfMode.Eco);
        if (!FullSpeedMode) HiddenModes.Add(PerfMode.FullSpeed);
        // старый конфиг мог прийти сразу с EcoMode/FullSpeedMode — разложим и его
        HiddenModesBySource = ModeVisibility.Split(HiddenModes);
        // Balance намеренно НЕ прячем: его отвергает прошивка Book Pro 14, но на Redmi Book
        // Pro 15 2022 это один из двух рабочих режимов, и спрятанный дефолтом он там не
        // перебирается вовсе — то есть никогда себя и не покажет. Пусть решает автоопределение
        // (XIC-44): на отказе CycleMode молча берёт следующий режим, а отвергнутый и от сети,
        // и от батареи уходит из видимых сам (XIC-57).
    }

    /// <summary>Запомнить режим для восстановления — только если опция включена и значение изменилось (бережём SSD).</summary>
    public void RememberMode(PerfMode mode)
    {
        if (!RestoreMode || StartPerfMode == mode) return;
        StartPerfMode = mode;
        Save();
    }
}
