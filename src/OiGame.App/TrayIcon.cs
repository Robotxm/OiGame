using System.Runtime.InteropServices;
using Windows.UI.ViewManagement;

namespace OiGame.App;

// The main window owns both native menus, even when hidden in the tray.
internal sealed class TrayIcon(nint window, Func<bool> isDarkTheme, Action restore, Action exit, Action taskbarCreated) : IDisposable
{
    private enum PreferredAppMode { Default = 0, AllowDark = 1, ForceDark = 2, ForceLight = 3 }

    private const uint Add = 0, Modify = 1, Delete = 2, SetFocus = 3, SetVersion = 4;
    private const uint InitMenuPopup = 0x0117, UninitMenuPopup = 0x0125;
    private const int Select = 0x400, KeySelect = 0x401, LeftButtonUp = 0x202, ContextMenu = 0x7B;
    private const uint OpenCommand = 1, ExitCommand = 2;
    private readonly uint _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private NotifyIconData _data = new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = window,
        Id = 1,
        Flags = 0x01 | 0x02 | 0x04 | 0x80, // NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP
        Callback = RegisterWindowMessageW("OiGame.TrayIcon"),
        Tip = "OiGame",
        Version = 4
    };
    private SubclassProc? _callback;
    private bool _registered;
    private nuint _themedMenu;
    private PreferredAppMode? _previousMode;

    public bool TryShow()
    {
        if (_registered) return true;
        if (_callback == null && !AttachToWindow()) return false;
        _registered = RegisterIcon();
        return _registered;
    }

    private bool AttachToWindow()
    {
        if (_data.Callback == 0 || _taskbarCreated == 0) return false;
        SubclassProc callback = WindowMessage;
        if (!SetWindowSubclass(window, callback, 1, 0)) return false;
        _callback = callback;
        // Explorer runs at normal integrity even when OiGame is elevated.
        const uint allow = 1;
        if (ChangeWindowMessageFilterEx(window, _data.Callback, allow, 0)
            && ChangeWindowMessageFilterEx(window, _taskbarCreated, allow, 0)) return true;
        Dispose();
        return false;
    }

    private bool RegisterIcon()
    {
        ExtractIconExW(Environment.ProcessPath!, 0, 0, out var smallIcon, 1);
        _data.Icon = smallIcon != 0 ? smallIcon : LoadIconW(0, 32512); // IDI_APPLICATION
        try
        {
            if (_data.Icon == 0) return false;
            if (!Shell_NotifyIconW(Add, ref _data) && !Shell_NotifyIconW(Modify, ref _data)) return false;
            if (Shell_NotifyIconW(SetVersion, ref _data)) return true;
            Shell_NotifyIconW(Delete, ref _data);
            return false;
        }
        finally
        {
            if (smallIcon != 0) DestroyIcon(smallIcon);
            _data.Icon = 0;
        }
    }

    private nint WindowMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        // The title bar (including Alt+Space) and TrackPopupMenuEx send the same
        // popup notifications. Only the outermost menu owns the process-wide change.
        if (message == InitMenuPopup && _themedMenu == 0 && !new AccessibilitySettings().HighContrast)
        {
            _themedMenu = wParam;
            _previousMode = TrySetMenuTheme(isDarkTheme() ? PreferredAppMode.ForceDark : PreferredAppMode.ForceLight);
        }
        else if (message == UninitMenuPopup && wParam == _themedMenu)
            RestoreMenuTheme();

        if (message == _taskbarCreated)
        {
            // Explorer discards notification icons on restart.
            _registered = false;
            taskbarCreated();
        }
        if (message != _data.Callback || (ushort)(lParam >> 16) != _data.Id)
            return DefSubclassProc(hwnd, message, wParam, lParam);
        switch ((int)lParam & 0xFFFF)
        {
            case LeftButtonUp:
            case Select:
            case KeySelect:
                restore();
                break;
            case ContextMenu:
                ShowMenu((short)wParam, (short)(wParam >> 16));
                break;
        }
        return 0;
    }

    private void ShowMenu(int x, int y)
    {
        var menu = CreatePopupMenu();
        if (menu == 0) { restore(); return; }
        uint command;
        try
        {
            AppendMenuW(menu, 0, OpenCommand, "打开 OiGame");
            AppendMenuW(menu, 0, ExitCommand, "退出");
            SetForegroundWindow(window);
            const uint returnCommand = 0x0100, rightButton = 0x0002;
            command = TrackPopupMenuEx(menu, returnCommand | rightButton, x, y, window, 0);
        }
        finally { DestroyMenu(menu); }
        if (command == OpenCommand) restore();
        else if (command == ExitCommand) exit();
        else Shell_NotifyIconW(SetFocus, ref _data);
    }

    private void RestoreMenuTheme()
    {
        if (_previousMode is { } mode) TrySetMenuTheme(mode);
        _previousMode = null;
        _themedMenu = 0;
    }

    private static PreferredAppMode? TrySetMenuTheme(PreferredAppMode mode)
    {
        // These UxTheme ordinals are undocumented. Keep the standard menu if unavailable.
        PreferredAppMode? previous = null;
        try
        {
            previous = SetPreferredAppMode(mode);
            FlushMenuThemes();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return previous;
    }

    public void Dispose()
    {
        if (_callback == null) return;
        RestoreMenuTheme();
        Shell_NotifyIconW(Delete, ref _data);
        _registered = false;
        const uint reset = 0;
        ChangeWindowMessageFilterEx(window, _data.Callback, reset, 0);
        ChangeWindowMessageFilterEx(window, _taskbarCreated, reset, 0);
        RemoveWindowSubclass(window, _callback, 1);
        _callback = null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("shell32.dll")] private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint ExtractIconExW(string file, int index, nint large, out nint small, uint count);
    [DllImport("user32.dll")] private static extern nint LoadIconW(nint module, nint name);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern bool ChangeWindowMessageFilterEx(nint hwnd, uint msg, uint action, nint filter);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint parameters);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("uxtheme.dll", EntryPoint = "#135")] private static extern PreferredAppMode SetPreferredAppMode(PreferredAppMode mode);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("uxtheme.dll", EntryPoint = "#136")] private static extern void FlushMenuThemes();
}
