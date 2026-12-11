using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using HenuSeatTurbo.Core;
using Microsoft.Win32;

namespace HenuSeatTurbo.Platform;

public static class WindowsIntegration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "座位预约助手";
    private const string RegistryValue = "HenuSeatTurbo";

    public static bool HasDesktop => OperatingSystem.IsWindows() && Environment.UserInteractive
        && Process.GetCurrentProcess().SessionId != 0 && GetShellWindow() != 0;

    public static void PrepareConsole()
    {
        if (OperatingSystem.IsWindows() && !Console.IsOutputRedirected && !Console.IsErrorRedirected)
            AttachConsole(uint.MaxValue);
        try { Console.InputEncoding = Encoding.UTF8; }
        catch (IOException) { }
        try { Console.OutputEncoding = Encoding.UTF8; }
        catch (IOException) { }
    }

    public static void ShowStartupError(string message) => MessageBoxW(0, message, AppName, 0x10);

    public static void OpenBrowser(string url, string? profileRoot = null)
    {
        _ = profileRoot;
        if (!OperatingSystem.IsWindows()) return;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || url.Any(char.IsControl))
        {
            ShowStartupError("无法打开浏览器。请输入有效的 HTTP 或 HTTPS 地址。");
            return;
        }

        if (TryShellExecuteOnSta(new ProcessStartInfo(url) { UseShellExecute = true })) return;

        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(windowsDirectory))
        {
            var explorer = new ProcessStartInfo(Path.Combine(windowsDirectory, "explorer.exe"))
            {
                UseShellExecute = false
            };
            explorer.ArgumentList.Add(url);
            if (TryStartBrowser(explorer)) return;
        }

        foreach (var executable in BrowserExecutables("chrome.exe")
            .Concat(BrowserExecutables("msedge.exe"))
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (TryStartInstalledBrowser(executable, url)) return;
        }

        ShowStartupError($"无法自动打开浏览器。请在浏览器地址栏输入以下地址。\n\n{url}");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IEnumerable<string?> BrowserExecutables(string fileName)
    {
        const string appPaths = @"Software\Microsoft\Windows\CurrentVersion\App Paths\";
        yield return ReadRegistryString(RegistryHive.CurrentUser, appPaths + fileName, null)?.Trim().Trim('"');
        yield return ReadRegistryString(RegistryHive.LocalMachine, appPaths + fileName, null)?.Trim().Trim('"');

        if (fileName == "msedge.exe")
        {
            yield return EdgeCdpLoginFallback.FindEdge();
            yield break;
        }

        foreach (var folder in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetEnvironmentVariable("ProgramW6432")
        })
        {
            if (!string.IsNullOrEmpty(folder))
                yield return Path.Combine(folder, "Google", "Chrome", "Application", fileName);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? ReadRegistryString(RegistryHive hive, string path, string? name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = root.OpenSubKey(path);
            return key?.GetValue(name) as string;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool TryStartInstalledBrowser(string? executable, string url)
    {
        if (executable is null || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            return false;

        // Let ArgumentList escape embedded quotes or trailing backslashes.
        if (!url.Contains('"') && !url.EndsWith('\\')
            && TryShellExecuteOnSta(new ProcessStartInfo(executable)
            {
                UseShellExecute = true,
                Arguments = $"\"{url}\""
            }))
            return true;

        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        start.ArgumentList.Add(url);
        return TryStartBrowser(start, checkExitCode: true);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool TryShellExecuteOnSta(ProcessStartInfo start)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return TryStartBrowser(start);

        var started = false;
        var thread = new Thread(() => started = TryStartBrowser(start)) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread.Join(5000) && started;
    }

    private static bool TryStartBrowser(ProcessStartInfo start, bool checkExitCode = false)
    {
        try
        {
            using var process = Process.Start(start);
            if (start.UseShellExecute) return true;

            return process is not null
                && (!checkExitCode || !process.WaitForExit(350) || process.ExitCode == 0);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    public static bool IsAutoStartEnabled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RegistryValue) is string command && !string.IsNullOrWhiteSpace(command);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        { return false; }
    }

    public static void SetAutoStart(bool enable, string? dataDirectory = null)
    {
        if (!OperatingSystem.IsWindows()) throw new HenuException(ErrorKind.Rejected);
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enable) key.SetValue(RegistryValue, Quote(InstalledPath()) + Arguments(dataDirectory));
        else key.DeleteValue(RegistryValue, throwOnMissingValue: false);
    }

    public static async Task CreateDesktopShortcut(string? dataDirectory = null, CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows()) throw new HenuException(ErrorKind.Rejected);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!Directory.Exists(desktop)) throw new IOException();
        var executable = InstalledPath();
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        var scratch = Path.Combine(dataDirectory ?? Path.Combine(AppContext.BaseDirectory, "HenuSeatData"), "edge-app-v2", "tmp");
        Directory.CreateDirectory(scratch);
        start.Environment["TEMP"] = scratch;
        start.Environment["TMP"] = scratch;
        start.Environment["HENU_SHORTCUT"] = Path.Combine(desktop, AppName + ".lnk");
        start.Environment["HENU_EXE"] = executable;
        start.Environment["HENU_SHORTCUT_ARGS"] = Arguments(dataDirectory).TrimStart();
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("$ErrorActionPreference='Stop'; $shell=New-Object -ComObject WScript.Shell; "
            + "$link=$shell.CreateShortcut($env:HENU_SHORTCUT); $link.TargetPath=$env:HENU_EXE; "
            + "$link.WorkingDirectory=[IO.Path]::GetDirectoryName($env:HENU_EXE); "
            + "$link.Arguments=$env:HENU_SHORTCUT_ARGS; $link.Save()");
        using var process = Process.Start(start) ?? throw new IOException();
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0 || !File.Exists(start.Environment["HENU_SHORTCUT"])) throw new IOException();
    }

    private static string InstalledPath()
    {
        var path = Environment.ProcessPath;
        if (path is null || Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new HenuException(ErrorKind.Rejected);
        return path;
    }

    private static string Arguments(string? directory) =>
        directory is null ? "" : " --data-dir " + Quote(Path.TrimEndingDirectorySeparator(directory));

    private static string Quote(string value)
    {
        var trailingSlash = value.Length - value.TrimEnd('\\').Length;
        return "\"" + value + new string('\\', trailingSlash) + "\"";
    }

    public static Tray? StartTray(AppController app, Action focus, Action exit)
    {
        if (!HasDesktop) return null;
        var tray = new Tray(app, focus, exit);
        try { tray.Start(); return tray; }
        catch (Exception error) when (error is InvalidOperationException or PlatformNotSupportedException
            or Win32Exception) { tray.Dispose(); return null; }
    }

    public sealed class Tray : IDisposable
    {
        private const uint TrayMessage = 0x8001;
        private const uint StateMessage = 0x8002;
        private const uint BalloonMessage = 0x8003;
        private const uint CloseMessage = 0x0010;
        private const uint NifInfo = 0x10;
        private const uint NimAdd = 0, NimModify = 1, NimDelete = 2;
        private readonly AppController _app;
        private readonly Action _focus;
        private readonly Action _exit;
        private readonly Thread _thread;
        private readonly WindowProcedure _procedure;
        private readonly CancellationTokenSource _stop = new();
        private nint _window;
        private nint _icon;
        private uint _taskbarCreated;
        private bool _added;
        private string? _balloon;

        internal Tray(AppController app, Action focus, Action exit)
        {
            _app = app;
            _focus = focus;
            _exit = exit;
            _procedure = WindowProc;
            _thread = new Thread(MessageLoop) { IsBackground = true, Name = "座位助手托盘" };
        }

        internal void Start()
        {
            if (OperatingSystem.IsWindows())
                _thread.SetApartmentState(ApartmentState.STA);
            _app.Changed += Update;
            _app.BookingNotice += Notify;
            _thread.Start();
        }

        private void Update(string kind, string _)
        {
            var window = Volatile.Read(ref _window);
            if (window != 0 && kind == "state") PostMessageW(window, StateMessage, 0, 0);
        }

        private void Notify(string message)
        {
            Volatile.Write(ref _balloon, message);
            var window = Volatile.Read(ref _window);
            if (window != 0) PostMessageW(window, BalloonMessage, 0, 0);
        }

        private void MessageLoop()
        {
            var name = "HenuSeatTurbo.Tray." + Environment.ProcessId;
            var instance = GetModuleHandleW(null);
            var window = (nint)0;
            var registered = false;
            try
            {
                var type = new WindowClass
                {
                    Size = (uint)Marshal.SizeOf<WindowClass>(), Procedure = _procedure, Instance = instance, ClassName = name
                };
                registered = RegisterClassExW(ref type) != 0;
                if (!registered || _stop.IsCancellationRequested) return;
                window = CreateWindowExW(0, name, AppName, 0, 0, 0, 0, 0, 0, 0, instance, 0);
                if (window == 0) return;
                Volatile.Write(ref _window, window);
                if (_stop.IsCancellationRequested) return;
                _icon = MakeIcon(instance);
                if (_icon == 0) return;
                _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
                AddIcon(window);
                while (GetMessageW(out var message, 0, 0, 0) > 0)
                {
                    TranslateMessage(ref message);
                    DispatchMessageW(ref message);
                }
            }
            catch (Exception error) when (error is ExternalException or InvalidOperationException) { }
            finally
            {
                Volatile.Write(ref _window, 0);
                if (_added)
                {
                    var data = IconData(window);
                    Shell_NotifyIconW(NimDelete, ref data);
                }
                if (_icon != 0) DestroyIcon(_icon);
                if (window != 0) DestroyWindow(window);
                if (registered) UnregisterClassW(name, instance);
                GC.KeepAlive(_procedure);
            }
        }

        private NotifyIconData IconData(nint window) => new()
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = window, Id = 1, Callback = TrayMessage,
            Icon = _icon, Tip = AppName + (_app.ScheduleEnabled ? " · 定时预约已开启" : " · 定时预约已暂停"),
            Info = "", InfoTitle = ""
        };

        private void AddIcon(nint window)
        {
            var data = IconData(window);
            data.Flags = 0x1 | 0x2 | 0x4;
            _added = Shell_NotifyIconW(NimAdd, ref data);
        }

        private nint WindowProc(nint window, uint message, nuint wParam, nint lParam)
        {
            try
            {
                if (message == CloseMessage)
                {
                    EndMenu();
                    PostQuitMessage(0);
                    return 0;
                }
                if (message == TrayMessage)
                {
                    if ((uint)lParam == 0x0205) ShowMenu(window);
                    else if ((uint)lParam == 0x0203) RunCommand(1);
                    return 0;
                }
                if (message == _taskbarCreated && message != 0) { AddIcon(window); return 0; }
                if (message is StateMessage or BalloonMessage)
                {
                    var data = IconData(window);
                    data.Flags = message == StateMessage ? 0x4u : NifInfo;
                    if (message == BalloonMessage)
                    {
                        var text = Volatile.Read(ref _balloon) ?? "";
                        data.Info = text[..Math.Min(text.Length, 255)];
                        data.InfoTitle = AppName;
                        data.InfoFlags = 1;
                    }
                    Shell_NotifyIconW(NimModify, ref data);
                    return 0;
                }
            }
            catch (Exception) { /* Keep managed errors from escaping the native callback. */ }
            return DefWindowProcW(window, message, wParam, lParam);
        }

        private void ShowMenu(nint window)
        {
            var menu = CreatePopupMenu();
            if (menu == 0) return;
            try
            {
                var action = _app.TrayAction;
                AppendMenuW(menu, 0, 1, "打开座位预约助手");
                AppendMenuW(menu, 0, 2, "查看当前座位");
                AppendMenuW(menu, action is null ? 0x1u : 0u, 3, action == "back" ? "回到座位" : "一键暂离");
                AppendMenuW(menu, 0, 4, _app.ScheduleEnabled ? "暂停定时预约" : "开启每天定时预约");
                AppendMenuW(menu, 0x800, 0, null);
                AppendMenuW(menu, 0, 5, "彻底退出");
                if (!GetCursorPos(out var point)) return;
                SetForegroundWindow(window);
                var command = TrackPopupMenuEx(menu, 0x0100 | 0x0002, point.X, point.Y, window, 0);
                PostMessageW(window, 0, 0, 0);
                if (command != 0) RunCommand(command);
            }
            finally { DestroyMenu(menu); }
        }

        private void RunCommand(uint command) => _ = Task.Run(async () =>
        {
            try
            {
                if (command is 1 or 2) _focus();
                else if (command == 5) _exit();
                else if (command == 3)
                    await _app.ExecuteAsync(token => _app.TrayAction is { } action
                        ? _app.SeatActionAsync(action, "today", token) : Task.FromResult<object>(new { }), _stop.Token);
                else if (command == 4)
                    await _app.ExecuteAsync(token => _app.ToggleAsync(!_app.ScheduleEnabled, token), _stop.Token);
            }
            catch (Exception error) when (!_stop.IsCancellationRequested) { Notify(AppController.ErrorText(error)); }
            catch (Exception) { }
        });

        public void Dispose()
        {
            _app.Changed -= Update;
            _app.BookingNotice -= Notify;
            _stop.Cancel();
            var window = Volatile.Read(ref _window);
            if (window != 0) PostMessageW(window, CloseMessage, 0, 0);
            if (_thread.IsAlive) _thread.Join(800);
        }
    }

    private static nint MakeIcon(nint instance)
    {
        const int side = 32;
        var embedded = instance != 0 ? LoadImageW(instance, 32512, 1, side, side, 0) : 0;
        if (embedded != 0) return embedded;

        var info = new BitmapInfo { Size = (uint)Marshal.SizeOf<BitmapInfo>(), Width = side, Height = -side, Planes = 1, Bits = 32 };
        var color = CreateDIBSection(0, ref info, 0, out var bits, 0, 0);
        if (color == 0) return 0;
        var mask = CreateBitmap(side, side, 1, 1, new byte[side * 4]);
        try
        {
            var image = new int[side * side];
            const int forest = unchecked((int)0xFF23352E);
            const int mint = unchecked((int)0xFFD5E6CB);
            const int gold = unchecked((int)0xFFF3D478);
            for (var y = 0; y < side; y++)
            for (var x = 0; x < side; x++)
            {
                var inBadge = x is >= 2 and <= 27 && y is >= 2 and <= 27
                    && !(x is 2 or 27 && y is 2 or 27);
                var inBacking = !inBadge && x is >= 4 and <= 29 && y is >= 4 and <= 29
                    && !(x is 4 or 29 && y is 4 or 29);
                if (inBacking) { image[y * side + x] = forest; continue; }
                if (!inBadge) continue;

                var border = x is 2 or 27 || y is 2 or 27;
                var hColumns = (x is 8 or 10 or 12 or 17 or 19 or 21) && y is >= 7 and <= 22;
                var deskLine = y is 14 or 15 && x is >= 12 and <= 17;
                var goldBar = y is 17 or 18 && x is >= 13 and <= 16;
                image[y * side + x] = border || hColumns || deskLine ? forest : goldBar ? gold : mint;
            }
            Marshal.Copy(image, 0, bits, image.Length);
            var icon = new IconInfo { IsIcon = 1, Mask = mask, Color = color };
            return mask == 0 ? 0 : CreateIconIndirect(ref icon);
        }
        finally
        {
            if (mask != 0) DeleteObject(mask);
            DeleteObject(color);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Size, Style;
        public WindowProcedure Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
        public nint SmallIcon;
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
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Timeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Point Point;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { public int IsIcon; public uint X, Y; public nint Mask, Color; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPixels, YPixels;
        public uint ColorsUsed, ImportantColors;
    }

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint GetModuleHandleW(string? module);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern ushort RegisterClassExW(ref WindowClass type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool UnregisterClassW(string name, nint instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint CreateWindowExW(uint extra, string type, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint DefWindowProcW(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetMessageW(out Message message, nint window, uint first, uint last);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint DispatchMessageW(ref Message message);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool AppendMenuW(nint menu, uint flags, nuint item, string? label);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern bool EndMenu();
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint LoadImageW(nint instance, nint name, uint type, int cx, int cy, uint load);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint CreateIconIndirect(ref IconInfo icon);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool Shell_NotifyIconW(uint action, ref NotifyIconData data);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint CreateBitmap(int width, int height, uint planes, uint depth, byte[] bits);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
}
