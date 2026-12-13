using System;
using System.Numerics;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.XINPUT;

namespace LegendaryExplorer.Tools.LevelEditor;

[Flags]
internal enum GamepadControl
{
    None = 0,
    A = XINPUT_GAMEPAD_A,
    B = XINPUT_GAMEPAD_B,
    X = XINPUT_GAMEPAD_X,
    Y = XINPUT_GAMEPAD_Y,
    LB = XINPUT_GAMEPAD_LEFT_SHOULDER,
    RB = XINPUT_GAMEPAD_RIGHT_SHOULDER,
    DPadUp = XINPUT_GAMEPAD_DPAD_UP,
    DPadDown = XINPUT_GAMEPAD_DPAD_DOWN,
    DPadLeft = XINPUT_GAMEPAD_DPAD_LEFT,
    DPadRight = XINPUT_GAMEPAD_DPAD_RIGHT,
    L3 = XINPUT_GAMEPAD_LEFT_THUMB,
    R3 = XINPUT_GAMEPAD_RIGHT_THUMB,
    Back = XINPUT_GAMEPAD_BACK,
    Start = XINPUT_GAMEPAD_START,
    // Analog controls are outside XInput's 16-bit button mask.
    LS = 1 << 16,
    RS = 1 << 17,
    LT = 1 << 18,
    RT = 1 << 19
}

internal readonly record struct GamepadInput(Vector2 Move, Vector2 Look, float Lift, GamepadControl Buttons = default)
{
    public bool Fast { get; init; }

    public static GamepadInput FromState(XINPUT_GAMEPAD pad) => new(
        Stick(pad.sThumbLX, pad.sThumbLY, XINPUT_GAMEPAD_LEFT_THUMB_DEADZONE),
        Stick(pad.sThumbRX, pad.sThumbRY, XINPUT_GAMEPAD_RIGHT_THUMB_DEADZONE),
        Trigger(pad.bRightTrigger) - Trigger(pad.bLeftTrigger),
        (GamepadControl)pad.wButtons);

    // Remap the radius outside the dead zone to [0, 1], preserving direction even at the corners.
    private static Vector2 Stick(short x, short y, int deadZone)
    {
        var stick = new Vector2(x, y);
        float length = stick.Length();
        if (length <= deadZone) return Vector2.Zero;
        float amount = MathF.Min(1, (length - deadZone) / (short.MaxValue - deadZone));
        return stick * (amount / length);
    }

    private static float Trigger(byte value) =>
        Math.Max(0, value - XINPUT_GAMEPAD_TRIGGER_THRESHOLD) / (float)(byte.MaxValue - XINPUT_GAMEPAD_TRIGGER_THRESHOLD);
}

/// <summary>Poll the first connected controller. Empty XInput slots can be expensive to query every frame.</summary>
internal sealed class CameraGamepad
{
    private uint? connectedSlot;
    private long nextScan;

    public unsafe GamepadInput? Poll()
    {
        XINPUT_STATE state;
        if (connectedSlot is uint slot)
        {
            if (DirectX.XInputGetState(slot, &state) == 0) return GamepadInput.FromState(state.Gamepad);
            connectedSlot = null;
            return null;
        }

        long now = Environment.TickCount64;
        if (now < nextScan) return null;
        nextScan = now + 1000;
        for (uint i = 0; i < DirectX.XUSER_MAX_COUNT; i++)
        {
            if (DirectX.XInputGetState(i, &state) != 0) continue;
            connectedSlot = i;
            return GamepadInput.FromState(state.Gamepad);
        }
        return null;
    }
}
