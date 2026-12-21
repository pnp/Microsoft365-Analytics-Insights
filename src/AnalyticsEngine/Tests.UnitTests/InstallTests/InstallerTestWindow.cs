using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Tests.UnitTests.InstallTests
{
    internal static class InstallerTestWindow
    {
        // These are the installer design viewports, not Form.MinimumSize/Size after WinForms has constrained them.
        internal static readonly Size MainClientSize = new Size(1180, 800);
        internal static readonly Size MainMinimumSize = new Size(1000, 680);
        internal static readonly Size ReviewClientSize = new Size(820, 700);
        internal static readonly Size ReviewMinimumSize = new Size(760, 640);

        internal static void Show(Form form)
        {
            var simulateCap = Environment.GetEnvironmentVariable("INSTALLER_TEST_WINDOW_CAP") == "1";
            var cap = new Size(660, 500);
            if (simulateCap) CapWindow(form, cap);
            form.Show();
            Application.DoEvents();
            if (!simulateCap) return;
            var size = Bounds(form).Size;
            if (size.Width > cap.Width || size.Height > cap.Height)
                SetWindowSize(form, size, skipTracking: false);
            size = Bounds(form).Size;
            Assert.IsTrue(size.Width <= cap.Width && size.Height <= cap.Height, $"The per-window cap is not active: {size}.");
        }

        internal static void ShowAtClientSize(Form form, Size size)
        {
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-3000, -3000);
            form.ShowInTaskbar = false;
            Show(form);
            Resize(form, size, clientSize: true);
        }

        internal static void Resize(Form form, Size size, bool clientSize)
        {
            var outer = clientSize ? WindowSizeForClient(form, size) : size;
            SetWindowSize(form, outer, skipTracking: true);
            Application.DoEvents();
            AssertSize(form, size, clientSize);
        }

        private static void SetWindowSize(Form form, Size outer, bool skipTracking)
        {
            uint flags = 0x0002 /* SWP_NOMOVE */ | 0x0004 /* SWP_NOZORDER */ | 0x0010 /* SWP_NOACTIVATE */;
            // Skip the tracking-size message, not the WinForms resize/layout notification.
            if (skipTracking) flags |= 0x0400 /* SWP_NOSENDCHANGING */;
            if (!SetWindowPos(form.Handle, IntPtr.Zero, 0, 0, outer.Width, outer.Height, flags))
            {
                var error = Marshal.GetLastWin32Error();
                Assert.Fail($"Windows could not resize the '{form.Text}' layout fixture (error {error}).");
            }
        }

        internal static Size WindowSizeForClient(Form form, Size client) =>
            client + (Bounds(form).Size - ClientSize(form));

        internal static void AssertSize(Form form, Size size, bool clientSize)
        {
            var actual = clientSize ? ClientSize(form) : Bounds(form).Size;
            Assert.AreEqual(size, actual, $"Measure the requested '{form.Text}' layout fixture {(clientSize ? "client area" : "window")}.");
            Assert.AreEqual(size, clientSize ? form.ClientSize : form.Size, $"WinForms must lay out '{form.Text}' at the same size.");
        }

        internal static Rectangle Bounds(Form form)
        {
            Assert.IsTrue(GetWindowRect(form.Handle, out var bounds), $"Windows did not report the bounds for '{form.Text}'.");
            return Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        }

        private static Size ClientSize(Form form)
        {
            Assert.IsTrue(GetClientRect(form.Handle, out var rect), $"Windows did not report the client area for '{form.Text}'.");
            return new Size(rect.Right - rect.Left, rect.Bottom - rect.Top);
        }

        internal static void CapWindow(Form form, Size limit) => new CappedWindow(form, limit);

        // Only the current fixture HWND is constrained. No monitor, thread DPI or process settings are changed.
        private sealed class CappedWindow : NativeWindow
        {
            private readonly Size _limit;

            internal CappedWindow(Form form, Size limit)
            {
                _limit = limit;
                form.HandleCreated += (sender, args) => AssignHandle(form.Handle);
                if (form.IsHandleCreated) AssignHandle(form.Handle);
            }

            protected override void WndProc(ref Message message)
            {
                base.WndProc(ref message);
                if (message.Msg != 0x0046 /* WM_WINDOWPOSCHANGING */) return;
                var pos = Marshal.PtrToStructure<WindowPos>(message.LParam);
                if ((pos.Flags & 0x0001 /* SWP_NOSIZE */) != 0) return;
                pos.Width = Math.Min(pos.Width, _limit.Width);
                pos.Height = Math.Min(pos.Height, _limit.Height);
                Marshal.StructureToPtr(pos, message.LParam, false);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowPos
        {
            public IntPtr Handle, InsertAfter;
            public int X, Y, Width, Height;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetClientRect(IntPtr window, out NativeRect rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    }
}
