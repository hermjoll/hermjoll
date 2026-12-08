using Avalonia.Input;
using Laeradr.Peripherals.Input;

namespace Laeradr.Workbench;

/// <summary>
/// Translates Avalonia keyboard events into physical USB HID Usage Page 0x07 scancodes and modifier bitmasks.
/// </summary>
internal static class HidKeyMapper
{
    public static ushort MapKeyToHidUsage(Key key)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            return (ushort)(0x04 + (key - Key.A));
        }

        if (key is >= Key.D1 and <= Key.D9)
        {
            return (ushort)(0x1E + (key - Key.D1));
        }

        return key switch
        {
            Key.D0 => 0x27,
            Key.Enter => 0x28,
            Key.Escape => 0x29,
            Key.Back => 0x2A,
            Key.Tab => 0x2B,
            Key.Space => 0x2C,
            Key.OemMinus => 0x2D,
            Key.OemPlus => 0x2E,
            Key.Right => 0x4F,
            Key.Left => 0x50,
            Key.Down => 0x51,
            Key.Up => 0x52,
            Key.LeftShift => 0xE1,
            Key.RightShift => 0xE5,
            Key.LeftCtrl => 0xE0,
            Key.RightCtrl => 0xE4,
            Key.LeftAlt => 0xE2,
            Key.RightAlt => 0xE6,
            _ => 0x00,
        };
    }

    public static Laeradr.Peripherals.Input.KeyModifiers MapModifiers(Avalonia.Input.KeyModifiers modifiers)
    {
        var result = Laeradr.Peripherals.Input.KeyModifiers.None;
        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift))
        {
            result |= Laeradr.Peripherals.Input.KeyModifiers.LShift;
        }

        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Control))
        {
            result |= Laeradr.Peripherals.Input.KeyModifiers.LCtrl;
        }

        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Alt))
        {
            result |= Laeradr.Peripherals.Input.KeyModifiers.LAlt;
        }

        if (modifiers.HasFlag(Avalonia.Input.KeyModifiers.Meta))
        {
            result |= Laeradr.Peripherals.Input.KeyModifiers.LMeta;
        }

        return result;
    }
}
