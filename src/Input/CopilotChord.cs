namespace XiControl.Input;

/// <summary>
/// Решения для клавиши Copilot (XIC-89). Windows 11 шлёт её как аккорд Win+Shift+F23: Win и Shift
/// доходят до системы как есть, а F23 — признак, что это именно Copilot, а не руки человека.
/// Хук спрашивает про каждое F23; прочие клавиши сюда не попадают вовсе.
///
/// Глотаем пару «нажатие–отпускание» целиком: отпускание без нажатия дошло бы до приложения
/// «повисшим» F23. Поэтому отпускание глотается по памяти о нажатии, а не по модификаторам —
/// человек мог отпустить Win раньше, чем прошивка прислала отпускание F23. Голое F23 (без Win+Shift)
/// не наше: им пользуются макро-клавиатуры и переназначалки.
/// </summary>
public sealed class CopilotChord
{
    /// <summary>F23 — виртуальный код, которым прошивка помечает клавишу Copilot.</summary>
    public const int VkF23 = 0x86;

    public enum Verdict
    {
        /// <summary>Не наше — пропустить дальше.</summary>
        Pass,
        /// <summary>Наше, но действие уже запущено (автоповтор или отпускание) — проглотить.</summary>
        Swallow,
        /// <summary>Новое нажатие: проглотить, погасить «Пуск» и запустить действие.</summary>
        Fire,
    }

    private bool _held;

    /// <param name="down">Нажатие (а не отпускание).</param>
    /// <param name="win">Зажат Win (левый или правый) — на момент этого события.</param>
    /// <param name="shift">Зажат Shift.</param>
    public Verdict F23(bool down, bool win, bool shift)
    {
        if (!down)
        {
            if (!_held) return Verdict.Pass;
            _held = false;
            return Verdict.Swallow;
        }
        if (_held) return Verdict.Swallow; // автоповтор держит клавишу — действие один раз
        if (!win || !shift) return Verdict.Pass;
        _held = true;
        return Verdict.Fire;
    }

    /// <summary>Хук снят — забыть зажатое: следующее отпускание уже не наше.</summary>
    public void Reset() => _held = false;
}
