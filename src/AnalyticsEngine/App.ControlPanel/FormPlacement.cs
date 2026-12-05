using System;
using System.Drawing;
using System.Windows.Forms;

namespace App.ControlPanel
{
    /// <summary>
    /// Keeps the installer's windows on the screen they open on. The installer is not DPI-aware, so Windows hands it a
    /// scaled-down working area: 1280x672 on a 1080p screen at 150 % scaling, and about 1366x728 on a 1366x768 laptop. The
    /// main window (1196x839) and the deployment review dialog (836x739) are taller than that. Centring a window keeps only
    /// its top edge on the screen, so their bottom edge, with the buttons, ended up below it; and a dialog that can't be
    /// maximised could then only be fixed by dragging its top edge.
    /// </summary>
    internal static class FormPlacement
    {
        /// <summary>
        /// Shrinks the form, and its minimum size, to fit the working area, and moves it inside it. A form that already
        /// fits keeps its size. Call it from the form's Load event: for a modal dialog, Form.OnLoad centres the dialog on its
        /// owner before it raises Load, so the fit has the last word.
        /// </summary>
        internal static void FitToWorkingArea(Form form, Rectangle workingArea)
        {
            form.MinimumSize = new Size(Math.Min(form.MinimumSize.Width, workingArea.Width), Math.Min(form.MinimumSize.Height, workingArea.Height));
            form.Size = new Size(Math.Min(form.Width, workingArea.Width), Math.Min(form.Height, workingArea.Height));
            form.Location = new Point(
                Math.Max(workingArea.Left, Math.Min(form.Left, workingArea.Right - form.Width)),
                Math.Max(workingArea.Top, Math.Min(form.Top, workingArea.Bottom - form.Height)));
        }
    }
}
