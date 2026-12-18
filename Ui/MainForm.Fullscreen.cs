// MainForm (partial): page fullscreen. When the page puts an element in fullscreen (the editor preview), WebView2 only
// fills its own control and raises ContainsFullScreenElementChanged; the window has to cover the screen itself. On
// enter: remember the state and bounds, drop the frame styles (so Windows treats the window as fullscreen and the
// taskbar goes behind it), square the corners and cover the monitor the window is on. On exit: put everything back,
// the same monitor, size and maximised state.
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace SpartaClips
{
    public partial class MainForm
    {
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int idx);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int idx, IntPtr val);
        private const int GWL_STYLE = -16;
        private const uint SWP_NOZORDER = 0x0004, SWP_FRAMECHANGED = 0x0020, SWP_NOOWNERZORDER = 0x0200;
        private const int DWMWCP_DONOTROUND = 1;

        private bool _pageFs;
        private FormWindowState _fsState;
        private Rectangle _fsBounds;      // normal (restored) bounds before fullscreen
        private long _fsStyle;

        /// <summary>True while the page shows an element fullscreen (tests read it through the bridge).</summary>
        internal bool PageFullscreen => _pageFs;

        private void InitPageFullscreen(CoreWebView2 core)
        {
            core.ContainsFullScreenElementChanged += (s, e) =>
            {
                bool on = false; try { on = core.ContainsFullScreenElement; } catch { }
                try { SetPageFullscreen(on); } catch (Exception ex) { DiagLog.Line("WIN", "fullscreen " + on + " failed: " + ex.Message); }
            };
        }

        private void SetPageFullscreen(bool on)
        {
            if (on == _pageFs) return;
            if (on)
            {
                _fsState = WindowState == FormWindowState.Minimized ? FormWindowState.Normal : WindowState;
                _fsBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                var mon = Screen.FromHandle(Handle).Bounds;   // the monitor the window is on (before it changes size)
                _pageFs = true;
                if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
                _fsStyle = (long)GetWindowLongPtr(Handle, GWL_STYLE);
                long st = _fsStyle & ~(long)(WS_CAPTION | WS_THICKFRAME);
                SetWindowLongPtr(Handle, GWL_STYLE, (IntPtr)st);
                try { int pref = DWMWCP_DONOTROUND; DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int)); } catch { }
                SetWindowPos(Handle, IntPtr.Zero, mon.X, mon.Y, mon.Width, mon.Height, SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_FRAMECHANGED);
                DiagLog.Line("WIN", "page fullscreen on  monitor=" + mon + " saved=" + _fsBounds + " state=" + _fsState);
            }
            else
            {
                _pageFs = false;
                SetWindowLongPtr(Handle, GWL_STYLE, (IntPtr)_fsStyle);
                try { int pref = DWMWCP_ROUND; DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int)); } catch { }
                var b = _fsBounds;
                SetWindowPos(Handle, IntPtr.Zero, b.X, b.Y, b.Width, b.Height, SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_FRAMECHANGED);
                if (_fsState == FormWindowState.Maximized) WindowState = FormWindowState.Maximized;
                PostWinState();
                DiagLog.Line("WIN", "page fullscreen off restored=" + Bounds + " state=" + WindowState);
            }
        }

#if CDP_HOOK
        /// <summary>Test hook: window bounds, state and the monitor the window is on.</summary>
        internal string WindowInfoJson()
        {
            var mon = Screen.FromHandle(Handle);
            var rb = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            return "{\"rx\":" + rb.X + ",\"ry\":" + rb.Y + ",\"rw\":" + rb.Width + ",\"rh\":" + rb.Height + ",\"x\":" + Bounds.X + ",\"y\":" + Bounds.Y + ",\"w\":" + Bounds.Width + ",\"h\":" + Bounds.Height +
                   ",\"state\":\"" + WindowState + "\",\"fs\":" + (_pageFs ? "true" : "false") +
                   ",\"mon\":{\"x\":" + mon.Bounds.X + ",\"y\":" + mon.Bounds.Y + ",\"w\":" + mon.Bounds.Width + ",\"h\":" + mon.Bounds.Height + "}" +
                   ",\"hwnd\":" + Handle.ToInt64() + "}";
        }
#endif
    }
}
