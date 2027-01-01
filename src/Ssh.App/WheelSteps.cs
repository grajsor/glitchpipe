using System.Windows.Interop;
using static Ssh.App.TabNative;

namespace Ssh.App;

/// <summary>The wheel's turns and the small steps a touchpad or a fine wheel leaves for the next message.</summary>
internal sealed class WheelSteps
{
    private int _wheelTurned; // the part of a notch turned so far, up above 0
    private int _wheelTurnedSideways; // the same sideways, right above 0

    /// <summary>In 120ths of a notch; up or right is above 0.</summary>
    public static int Turn(MSG msg) => (short)(((long)msg.wParam >> 16) & 0xFFFF);

    /// <summary>
    /// The whole notches turned, down below 0. A touchpad or a fine wheel sends small steps: a part of a notch waits
    /// for the next message, and a turn the other way starts over.
    /// </summary>
    public int Notches(MSG msg)
    {
        int turn = Turn(msg);
        ref int turned = ref (msg.message == WmMouseHWheel ? ref _wheelTurnedSideways : ref _wheelTurned);
        if (Math.Sign(turn) == -Math.Sign(turned))
        {
            turned = 0;
        }

        (int notches, turned) = Math.DivRem(turned + turn, WheelNotch);
        return notches;
    }
}
