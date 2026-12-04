using XiControl.Wmi;

namespace XiControl.SystemIntegration;

/// <summary>
/// Держит выбранный режим производительности, когда прошивка сама меняет его на смене питания
/// (XIC-110, issue #109) — чистая логика, без WMI и таймеров.
///
/// RedmiBook Pro 16 2025 с родной зарядкой 140 Вт на подключении и отключении сам уходит в Auto
/// и объявляет это тем же событием 0x16, что и Fn+K; с медленной зарядкой — нет. Запретить это
/// прошивке без драйвера нельзя, поэтому выбранное возвращаем — как ChargeGuard возвращает лимит.
///
/// Событие прошивки неотличимо от нажатия Fn+K, поэтому отличаем по времени: смена режима в окне
/// <see cref="AfterMs"/> после смены питания — прошивка, а не человек. Уведомление Windows о питании
/// может прийти и ПОЗЖЕ события (в журнале #109 прошивка уже стояла в Auto к первому чтению после
/// смены питания) — поэтому смена питания задним числом отменяет «выбор», объявленный событием за
/// <see cref="BeforeMs"/> до неё.
///
/// Возврат — один на переход: упрётся прошивка (Full-speed на батарее не примет) — не воюем,
/// намерение остаётся и вернётся на следующем переходе, где его примут.
/// Потокобезопасна: события и питание — из UI-потока, сверка после паузы — с пула.
/// </summary>
public sealed class ModeHold
{
    public const int BeforeMs = 3000;  // событие раньше уведомления о питании
    public const int AfterMs = 10000;  // прошивка переключается в первые секунды — с запасом

    private const long Never = long.MinValue / 2; // «давно»: разность с ним не переполняется

    private readonly object _lock = new();
    private PerfMode? _intended;     // выбор человека
    private PerfMode? _beforeEvent;  // намерение до последнего выбора клавишей
    private long _eventAt = Never;
    private bool _eventPending;      // последний выбор пришёл событием и ещё может оказаться прошивкой
    private long _powerAt = Never;
    private bool _restored;          // возврат на этом переходе уже был

    /// <summary>Режим, который выбрал человек; null — пока неизвестно.</summary>
    public PerfMode? Intended { get { lock (_lock) return _intended; } }

    /// <summary>Явный выбор: меню, панель, Mi-кнопка, API, режим на старте.</summary>
    public void Choose(PerfMode mode)
    {
        lock (_lock) (_intended, _eventPending) = (mode, false);
    }

    /// <summary>Переход сеть↔батарея. true — «выбор», объявленный событием прямо перед ним,
    /// оказался прошивкой и отменён (намерение вернулось к прежнему).</summary>
    public bool PowerChanged(long nowMs)
    {
        lock (_lock)
        {
            (_powerAt, _restored) = (nowMs, false);
            if (!_eventPending || nowMs - _eventAt > BeforeMs) return false;
            (_intended, _eventPending) = (_beforeEvent, false);
            return true;
        }
    }

    /// <summary>
    /// Событие смены режима (0x16), <paramref name="mode"/> — что стоит в прошивке.
    /// Accept — это выбор человека: запомнить и показать. Иначе — прошивка на смене питания:
    /// не запоминать, а при расхождении с намерением вернуть <c>Restore</c>.
    /// <paramref name="want"/> — режим «Профилей питания» для текущего источника, если задан:
    /// он важнее последнего выбора.
    /// </summary>
    public (bool Accept, PerfMode? Restore) Firmware(PerfMode mode, long nowMs, PerfMode? want = null)
    {
        lock (_lock)
        {
            if (nowMs - _powerAt > AfterMs)
            {
                (_beforeEvent, _intended, _eventAt, _eventPending) = (_intended, mode, nowMs, true);
                return (true, null);
            }
            return (false, Target(mode, want));
        }
    }

    /// <summary>Сверка через паузу после смены питания — на случай, когда событие пришло раньше
    /// уведомления о питании или не пришло вовсе. Режим, который надо вернуть, или null.</summary>
    public PerfMode? Check(PerfMode? actual, long nowMs, PerfMode? want = null)
    {
        lock (_lock)
            return actual is PerfMode m && nowMs - _powerAt <= AfterMs ? Target(m, want) : null;
    }

    // под замком: расхождение с намерением — вернуть, но не больше раза за переход
    private PerfMode? Target(PerfMode actual, PerfMode? want)
    {
        if ((want ?? _intended) is not PerfMode target || target == actual || _restored) return null;
        _restored = true;
        return target;
    }
}
