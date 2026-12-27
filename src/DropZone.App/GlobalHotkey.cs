using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace DropZone.App;

/// <summary>One key combination that works in every program. To be used on the UI thread.</summary>
sealed class GlobalHotkey : IDisposable
{
    const int WmHotkey = 0x0312;
    const uint NoRepeat = 0x4000;
    const int AlreadyRegistered = 1409;
    static readonly IntPtr MessageOnly = -3;

    readonly HwndSource _window = new(new HwndSourceParameters("DropZone hotkey") { ParentWindow = MessageOnly, WindowStyle = 0 });
    int _id;

    public event Action? Pressed;

    public GlobalHotkey() => _window.AddHook(OnMessage);

    /// <summary>Changes the combination, "" for none. When that fails the previous one stays.</summary>
    /// <returns>What is wrong, or null when it worked.</returns>
    public string? Set(string combination)
    {
        var next = 0;
        if (combination.Length > 0)
        {
            if (Parse(combination) is not { } gesture)
                return $"\"{combination}\" is not a hotkey; write it like Ctrl+Alt+V";

            // The modifiers have the same values in WPF and in Windows.
            next = _id + 1;
            if (!RegisterHotKey(_window.Handle, next, (uint)gesture.Modifiers | NoRepeat, (uint)KeyInterop.VirtualKeyFromKey(gesture.Key)))
                return Marshal.GetLastPInvokeError() is AlreadyRegistered
                    ? $"The hotkey {combination} is already taken by another program"
                    : $"The hotkey {combination} cannot be used: {Marshal.GetLastPInvokeErrorMessage()}";
        }

        if (_id > 0) UnregisterHotKey(_window.Handle, _id);
        _id = next;
        return null;
    }

    /// <summary>Null as well for a letter without Ctrl, Alt or Win, which nobody could type any more.</summary>
    static KeyGesture? Parse(string combination)
    {
        try
        {
            return new KeyGestureConverter().ConvertFromInvariantString(combination) is KeyGesture { Key: not Key.None } gesture
                ? gesture
                : null;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotkey) Pressed?.Invoke();
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_id > 0) UnregisterHotKey(_window.Handle, _id);
        _window.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr window, int id);
}
