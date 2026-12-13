using LegendaryExplorer.Misc;
using LegendaryExplorer.Resources;
using LegendaryExplorerCore.Gammtek;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.SharpDX;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Input;
using D2D = SharpDX.Direct2D1;
using DW = SharpDX.DirectWrite;
using LECTexture2D = LegendaryExplorerCore.Unreal.Classes.Texture2D;

namespace LegendaryExplorer.Tools.LevelEditor.Scene3D;

public partial class MeshRenderContext
{
    [Flags]
    private enum KeyStates
    {
        None = 0,
        W = 0b1,
        A = 0b10,
        S = 0b100,
        D = 0b1000,
        Q = 0b10000,
        E = 0b100000,
        Shift = 0b1000000
    }

    private KeyStates PressedKeys;
    private MouseButtons PressedMouseButton;

    internal virtual GamepadInput? GetCameraGamepadInput(float timestep) => null;
    private bool gamepadConnected;
    private const float GamepadLookRadiansPerSecond = MathF.PI;

    private float Axis(KeyStates positive, KeyStates negative, float analog) =>
        Math.Clamp(analog + (PressedKeys.HasFlag(positive) ? 1 : 0) - (PressedKeys.HasFlag(negative) ? 1 : 0), -1f, 1f);

    private void RotateCamera(float yaw, float pitch)
    {
        Camera.Yaw += yaw;
        Camera.Pitch = (Camera.Pitch + pitch).Clamp(-MathF.PI / 2 + 0.01f, MathF.PI / 2 - 0.01f);
    }

    /// <summary>
    /// Units per second the first-person camera flies at with WASD/QE or full stick travel. A scroll notch and a dragged pixel move it
    /// as far as that speed does in <see cref="ScrollNotchSeconds"/> and <see cref="DragPixelSeconds"/>
    /// </summary>
    public float CameraSpeed { get; set; } = DefaultCameraSpeed;
    public const float DefaultCameraSpeed = 500.0f;
    /// <summary>Shift speeds up flight and scrolling. The right bumper speeds up flight.</summary>
    public const float FastCameraMultiplier = 10f;
    private const float ScrollNotchSeconds = 0.2f;
    private const float DragPixelSeconds = 1 / 60f;
    /// <summary>
    /// Per second, how quickly the first-person camera's velocity closes on the one WASD/QE ask for: UE3's editor camera's
    /// MovementVelocityDampingAmount, so it eases in and out over about a tenth of a second (FEditorCameraController::UpdatePosition)
    /// </summary>
    private const float CameraVelocityDamping = 10f;
    /// <summary>World-space units per second the first-person camera is coasting at</summary>
    private Vector3 CameraVelocity;

    //a camera drag keeps moving the camera outside the viewport, and its release there still ends it
    public override bool HoldsMouseCapture => PressedMouseButton is not MouseButtons.None;

    private System.Drawing.Point mouseDownPos;
    public override bool MouseDown(MouseButtons button, int x, int y)
    {
        if (PressedMouseButton is MouseButtons.None)
        {
            mouseDownPos = new System.Drawing.Point(x, y);
            PressedMouseButton = button;
        }
        return false;
    }

    public override bool MouseUp(MouseButtons button, int x, int y)
    {
        PressedMouseButton = MouseButtons.None;

        //if it moved any significant amount, we count it as a drag
        return Math.Abs(x - mouseDownPos.X) > 3 || Math.Abs(y - mouseDownPos.Y) > 3;
    }

    private System.Drawing.Point lastMouse;
    public override bool MouseMove(int x, int y)
    {
        bool handled = false;
        int xDiff = (x - lastMouse.X);
        int yDiff = (y - lastMouse.Y);
        if (Camera.IsOrthographic)
        {
            switch (PressedMouseButton)
            {
                case MouseButtons.Left:
                case MouseButtons.Middle:
                    //the view follows the cursor (screen y grows downward)
                    float worldPerPixel = Camera.OrthoWidth / Width;
                    var (right, up) = Camera.OrthoScreenAxes;
                    Camera.Position += (-xDiff * right + yDiff * up) * worldPerPixel;
                    handled = true;
                    break;
                case MouseButtons.Right:
                    Camera.OrthoWidth *= MathF.Pow(1.01f, yDiff);
                    Camera.OrthoWidth = MathF.Max(Camera.OrthoWidth, 1f);
                    handled = true;
                    break;
            }
        }
        else if (Camera.FirstPerson)
        {
            switch (PressedMouseButton)
            {
                case MouseButtons.Left:
                    var camFwd = (Camera.CameraForward with { Z = 0 }).Normal();
                    Camera.Position += camFwd * -yDiff * (CameraSpeed * DragPixelSeconds);
                    Camera.Yaw += xDiff * 0.01f;
                    handled = true;
                    break;
                case MouseButtons.Middle:
                    Camera.Position += Camera.CameraRight * -xDiff * (CameraSpeed * DragPixelSeconds);
                    Camera.Position += Camera.CameraUp * yDiff * (CameraSpeed * DragPixelSeconds);
                    handled = true;
                    break;
                case MouseButtons.Right:
                    RotateCamera(xDiff * 0.01f, -yDiff * 0.01f);
                    handled = true;
                    break;
            }
        }
        else
        {
            switch (PressedMouseButton)
            {
                //orbiting
                case MouseButtons.Left:
                    RotateCamera(xDiff * 0.01f, -yDiff * 0.01f);
                    handled = true;
                    break;
                //panning
                case MouseButtons.Middle:
                    Camera.Position -= Camera.CameraRight * xDiff * Camera.FocusDepth * 0.004f;
                    Camera.Position += Camera.CameraUp * yDiff * Camera.FocusDepth * 0.004f;
                    handled = true;
                    break;
                //zooming
                case MouseButtons.Right:
                    Camera.FocusDepth += yDiff * Camera.FocusDepth * 0.1f * 0.1f;
                    if (Camera.FocusDepth < 0.1) Camera.FocusDepth = 0.1f;
                    handled = true;
                    break;
            }
        }
        lastMouse = new System.Drawing.Point(x, y);
        return handled;
    }

    public override bool MouseScroll(int delta, ModifierKeys modifiers)
    {
        if (Camera.IsOrthographic)
        {
            Camera.OrthoWidth *= MathF.Pow(1.2f, -Math.Sign(delta));
            Camera.OrthoWidth = MathF.Max(Camera.OrthoWidth, 1f);
        }
        else if (Camera.FirstPerson)
        {
            float notches = delta / (float)Mouse.MouseWheelDeltaForOneLine;
            float speed = CameraSpeed * (modifiers.HasFlag(ModifierKeys.Shift) ? FastCameraMultiplier : 1);
            Camera.Position += Camera.CameraForward * (speed * ScrollNotchSeconds * notches);
        }
        else
        {
            Camera.FocusDepth *= MathF.Pow(1.2f, -Math.Sign(delta)); // kinda hacky because this moves in constant increments regardless of how far the user scrolls.
        }
        return true;
    }

    /// <summary>
    /// Handles key down events. Returns true if the key was accepted.
    /// </summary>
    /// <param name="key"></param>
    /// <returns></returns>
    public override bool KeyDown(Key key)
    {
        switch (key)
        {
            case Key.W:
                PressedKeys |= KeyStates.W;
                return true;
            case Key.S:
                PressedKeys |= KeyStates.S;
                return true;
            case Key.A:
                PressedKeys |= KeyStates.A;
                return true;
            case Key.D:
                PressedKeys |= KeyStates.D;
                return true;
            case Key.Q:
                PressedKeys |= KeyStates.Q;
                return true;
            case Key.E:
                PressedKeys |= KeyStates.E;
                return true;
            //tracked for fast movement, but left unhandled: Shift is also a modifier for clicks
            case Key.LeftShift or Key.RightShift:
                PressedKeys |= KeyStates.Shift;
                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// Handles key up events. Returns true if the key was accepted.
    /// </summary>
    /// <param name="key"></param>
    /// <returns></returns>
    public override bool KeyUp(Key key)
    {
        switch (key)
        {
            case Key.W:
                PressedKeys &= ~KeyStates.W;
                return true;
            case Key.S:
                PressedKeys &= ~KeyStates.S;
                return true;
            case Key.A:
                PressedKeys &= ~KeyStates.A;
                return true;
            case Key.D:
                PressedKeys &= ~KeyStates.D;
                return true;
            case Key.Q:
                PressedKeys &= ~KeyStates.Q;
                return true;
            case Key.E:
                PressedKeys &= ~KeyStates.E;
                return true;
            case Key.LeftShift or Key.RightShift:
                PressedKeys &= ~KeyStates.Shift;
                return false;
            default:
                return false;
        }
    }

    public override bool LostKeyboardFocus()
    {
        bool handled = PressedKeys is not KeyStates.None;

        PressedKeys = KeyStates.None;

        return handled;
    }

    public override bool LostMouseFocus()
    {
        bool handled = PressedMouseButton is not MouseButtons.None;

        PressedMouseButton = MouseButtons.None;

        return handled;
    }
}
