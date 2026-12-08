using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace VRCVideoCacher.Utils;

public static class WindowAttention
{
    private static readonly Serilog.ILogger Log = Program.Logger.ForContext(typeof(WindowAttention));

    public static void Request(Window window)
    {
        var handle = window.TryGetPlatformHandle();
        if (handle == null || handle.Handle == IntPtr.Zero)
            return;

        try
        {
            if (OperatingSystem.IsWindows())
                FlashWin32(handle.Handle);
            else if (OperatingSystem.IsLinux() && handle.HandleDescriptor == "XID")
                DemandAttentionX11(handle.Handle);
        }
        catch (Exception ex)
        {
            // Must stay below Error level, or the error popup would trigger another request
            Log.Warning(ex, "Failed to request window attention");
        }
    }

    #region Win32

    private const uint FlashwTray = 0x2;
    private const uint FlashwTimerNoFg = 0xC;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWInfo
    {
        public uint CbSize;
        public IntPtr Hwnd;
        public uint DwFlags;
        public uint UCount;
        public uint DwTimeout;
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashWInfo pwfi);

    private static void FlashWin32(IntPtr hwnd)
    {
        var info = new FlashWInfo
        {
            CbSize = (uint)Marshal.SizeOf<FlashWInfo>(),
            Hwnd = hwnd,
            DwFlags = FlashwTray | FlashwTimerNoFg
        };
        FlashWindowEx(ref info);
    }

    #endregion

    #region X11

    private const string LibX11 = "libX11.so.6";
    private const int ClientMessage = 33;
    private const long SubstructureNotifyMask = 1L << 19;
    private const long SubstructureRedirectMask = 1L << 20;
    private const long NetWmStateAdd = 1;
    private const long SourceApplication = 1;

    [StructLayout(LayoutKind.Sequential, Size = 192)]
    private struct XClientMessageEvent
    {
        public int Type;
        public IntPtr Serial;
        public int SendEvent;
        public IntPtr Display;
        public IntPtr Window;
        public IntPtr MessageType;
        public int Format;
        public IntPtr Data0;
        public IntPtr Data1;
        public IntPtr Data2;
        public IntPtr Data3;
        public IntPtr Data4;
    }

    [DllImport(LibX11)]
    private static extern IntPtr XOpenDisplay(IntPtr displayName);

    [DllImport(LibX11)]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport(LibX11)]
    private static extern IntPtr XDefaultRootWindow(IntPtr display);

    [DllImport(LibX11)]
    private static extern IntPtr XInternAtom(IntPtr display, string atomName, bool onlyIfExists);

    [DllImport(LibX11)]
    private static extern int XSendEvent(IntPtr display, IntPtr window, bool propagate, IntPtr eventMask, ref XClientMessageEvent ev);

    private static void DemandAttentionX11(IntPtr window)
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero)
            return;

        try
        {
            var ev = new XClientMessageEvent
            {
                Type = ClientMessage,
                Window = window,
                MessageType = XInternAtom(display, "_NET_WM_STATE", false),
                Format = 32,
                Data0 = (IntPtr)NetWmStateAdd,
                Data1 = XInternAtom(display, "_NET_WM_STATE_DEMANDS_ATTENTION", false),
                Data3 = (IntPtr)SourceApplication
            };
            XSendEvent(display, XDefaultRootWindow(display), false,
                (IntPtr)(SubstructureRedirectMask | SubstructureNotifyMask), ref ev);
        }
        finally
        {
            XCloseDisplay(display);
        }
    }

    #endregion
}
