/*
 * Parameter tooltip popup for StrategyParametersUi (hover ToolTipText + click Form).
*/

using System;
using System.Drawing;
using System.Windows.Forms;

namespace OsEngine.Entity
{
    /// <summary>
    /// Небольшое всплывающее окно с пояснением параметра (по клику/выделению).
    /// </summary>
    public static class ParameterTooltipPopup
    {
        private static Form _openPopup;
        private static readonly object Sync = new object();

        public static void Show(string parameterName, string tooltipText)
        {
            if (string.IsNullOrWhiteSpace(tooltipText))
            {
                return;
            }

            lock (Sync)
            {
                try
                {
                    if (_openPopup != null && !_openPopup.IsDisposed)
                    {
                        _openPopup.Close();
                        _openPopup.Dispose();
                        _openPopup = null;
                    }
                }
                catch
                {
                    _openPopup = null;
                }

                string title = string.IsNullOrWhiteSpace(parameterName) ? "Параметр" : parameterName.Trim();
                var form = new Form
                {
                    Text = title,
                    FormBorderStyle = FormBorderStyle.FixedToolWindow,
                    StartPosition = FormStartPosition.Manual,
                    ShowInTaskbar = false,
                    TopMost = true,
                    MinimizeBox = false,
                    MaximizeBox = false,
                    ClientSize = new Size(380, 140),
                    BackColor = Color.FromArgb(28, 32, 38),
                    ForeColor = Color.FromArgb(230, 230, 230),
                    Font = new Font("Segoe UI", 9.5F, FontStyle.Regular)
                };

                var label = new Label
                {
                    Text = tooltipText.Trim(),
                    Dock = DockStyle.Fill,
                    Padding = new Padding(12),
                    AutoSize = false,
                    ForeColor = Color.FromArgb(230, 230, 230),
                    BackColor = Color.Transparent
                };

                form.Controls.Add(label);

                Point mouse = Control.MousePosition;
                Rectangle wa = Screen.FromPoint(mouse).WorkingArea;
                int x = mouse.X + 14;
                int y = mouse.Y + 14;
                if (x + form.Width > wa.Right)
                {
                    x = wa.Right - form.Width - 8;
                }

                if (y + form.Height > wa.Bottom)
                {
                    y = wa.Bottom - form.Height - 8;
                }

                form.Location = new Point(Math.Max(wa.Left, x), Math.Max(wa.Top, y));
                form.Deactivate += (_, __) =>
                {
                    try
                    {
                        form.Close();
                    }
                    catch
                    {
                        // ignore
                    }
                };
                form.FormClosed += (_, __) =>
                {
                    lock (Sync)
                    {
                        if (ReferenceEquals(_openPopup, form))
                        {
                            _openPopup = null;
                        }
                    }
                };

                _openPopup = form;
                form.Show();
            }
        }

        public static void CloseOpen()
        {
            lock (Sync)
            {
                try
                {
                    if (_openPopup != null && !_openPopup.IsDisposed)
                    {
                        _openPopup.Close();
                        _openPopup.Dispose();
                    }
                }
                catch
                {
                    // ignore
                }

                _openPopup = null;
            }
        }
    }
}
