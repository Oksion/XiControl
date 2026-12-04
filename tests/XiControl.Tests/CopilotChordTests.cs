using FluentAssertions;
using XiControl.Input;
using Xunit;
using V = XiControl.Input.CopilotChord.Verdict;

namespace XiControl.Tests;

/// <summary>
/// CopilotChord (XIC-89): F23 под Win+Shift — клавиша Copilot. Глотаем пару целиком,
/// действие — один раз на нажатие, чужое F23 не трогаем.
/// </summary>
public class CopilotChordTests
{
    [Fact]
    public void Chord_FiresOnce_AndSwallowsItsRelease()
    {
        var c = new CopilotChord();
        c.F23(down: true, win: true, shift: true).Should().Be(V.Fire);
        c.F23(down: false, win: true, shift: true).Should().Be(V.Swallow);
    }

    [Fact]
    public void AutoRepeat_IsSwallowed_WithoutSecondFire()
    {
        var c = new CopilotChord();
        c.F23(true, true, true).Should().Be(V.Fire);
        c.F23(true, true, true).Should().Be(V.Swallow);
        c.F23(true, true, true).Should().Be(V.Swallow);
        c.F23(false, true, true).Should().Be(V.Swallow);
        c.F23(true, true, true).Should().Be(V.Fire); // новое нажатие — снова действие
    }

    // Win отпущен раньше, чем пришло отпускание F23: оно всё равно наше — иначе
    // приложение получило бы «повисшее» отпускание без нажатия
    [Fact]
    public void Release_AfterModifiersLetGo_IsStillSwallowed()
    {
        var c = new CopilotChord();
        c.F23(true, true, true).Should().Be(V.Fire);
        c.F23(false, win: false, shift: false).Should().Be(V.Swallow);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void F23_WithoutFullChord_IsNotOurs(bool win, bool shift)
    {
        var c = new CopilotChord();
        c.F23(true, win, shift).Should().Be(V.Pass);
        c.F23(false, win, shift).Should().Be(V.Pass);
    }

    [Fact]
    public void StrayRelease_Passes()
    {
        new CopilotChord().F23(false, true, true).Should().Be(V.Pass);
    }

    [Fact]
    public void Reset_ForgetsHeldKey()
    {
        var c = new CopilotChord();
        c.F23(true, true, true).Should().Be(V.Fire);
        c.Reset();
        c.F23(false, true, true).Should().Be(V.Pass);
    }
}
