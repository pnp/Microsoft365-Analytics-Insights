using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace App.ControlPanel
{
    /// <summary>
    /// Keeps the installer's windows on the screen they open on. The installer is not DPI-aware, so Windows hands it a
    /// scaled-down working area: 1280x672 on a 1080p screen at 150 % scaling, and about 1366x728 on a 1366x768 laptop. The
    /// main window (1196x839) and the deployment review dialog (836x739) are taller than that, and centring a window that is
    /// taller than the working area keeps only its top or its bottom edge inside it. Centred on the screen, the main window
    /// keeps its top edge, so its Back and Next buttons would have been below the working area. Centred on its owner, a
    /// dialog keeps its top or its bottom edge, depending on where its owner's centre is. With its top edge kept on a
    /// 1280x672 working area, all but the top 5 px of the review dialog's buttons would have been below it; the dialog can't
    /// be maximised, and shrinking it from its top edge leaves its buttons where they are, so an operator would have had to
    /// shrink it and then drag it up. These effects were calculated, not observed.
    /// </summary>
    internal static class FormPlacement
    {
        /// <summary>
        /// Fits the form to the working area of the screen it opens on. Call it from the form's Load event: for a modal
        /// dialog, Form.OnLoad applies a CenterParent or CenterScreen start position before it raises Load, so the fit has
        /// the last word.
        /// </summary>
        internal static void FitToScreen(Form form) =>
            FitToWorkingArea(form, Screen.FromHandle(PlacementWindow(form)).WorkingArea);

        /// <summary>
        /// The window whose screen the form opens on. With StartPosition = CenterParent, Form centres a modal dialog on its
        /// native owner window and chooses the location with the working area of that window's screen, but doesn't resize
        /// the dialog, so one larger than that working area can overlap another screen more than its owner's; the fit uses
        /// the owner's screen. ShowDialog() without an owner (the active window becomes the owner), and an owner that is not
        /// a Control, set that window without setting Form.Owner, so the owner is read from the window, not from Form.Owner.
        /// A window with no owner, such as the main window, opens on its own screen.
        /// </summary>
        internal static IntPtr PlacementWindow(Form form)
        {
            var owner = GetWindow(new HandleRef(form, form.Handle), GW_OWNER);
            return owner != IntPtr.Zero ? owner : form.Handle;
        }

        /// <summary>
        /// Shrinks the form, and its minimum size, to fit the working area, and moves it inside it. A form that already
        /// fits keeps its size.
        /// </summary>
        internal static void FitToWorkingArea(Form form, Rectangle workingArea)
        {
            form.MinimumSize = FitSize(form.MinimumSize, workingArea.Size);
            form.Size = FitSize(form.Size, workingArea.Size);
            // WinForms or Windows can clamp Size. Position against what was actually displayed.
            form.Location = FitLocation(form.Bounds, workingArea);
        }

        internal static Size FitSize(Size size, Size workingArea) =>
            new Size(Math.Min(size.Width, workingArea.Width), Math.Min(size.Height, workingArea.Height));

        internal static Point FitLocation(Rectangle bounds, Rectangle workingArea) =>
            new Point(
                Math.Max(workingArea.Left, Math.Min(bounds.Left, workingArea.Right - bounds.Width)),
                Math.Max(workingArea.Top, Math.Min(bounds.Top, workingArea.Bottom - bounds.Height)));

        private const int GW_OWNER = 4;

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(HandleRef window, int relationship);
    }
}
