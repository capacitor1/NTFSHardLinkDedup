using System;
using System.Windows.Forms;

namespace NTFSHardLinkDedup
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            ApplicationConfiguration.Initialize();

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) => ShowFatal("UI thread exception", e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                ShowFatal("Unhandled exception", e.ExceptionObject as Exception);

            Application.Run(new Form1());
        }

        private static void ShowFatal(string title, Exception? ex)
        {
            try
            {
                MessageBox.Show(
                    ex?.ToString() ?? "Unknown error.",
                    title,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            catch
            {
            }
        }
    }
}
