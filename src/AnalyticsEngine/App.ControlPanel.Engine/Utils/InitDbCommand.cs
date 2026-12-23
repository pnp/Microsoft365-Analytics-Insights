using App.ControlPanel.Engine.Models;
using System;
using System.IO;

namespace App.ControlPanel.Engine
{
    /// <summary>
    /// The <c>--initdb</c> operation: the database upgrade as another program runs it in this build, reading its output.
    /// </summary>
    public static class InitDbCommand
    {
        /// <summary>
        /// Upgrades the database. A failure is an exit code, not an unhandled exception: Windows would add a crash report to
        /// the output, and the installer that started this shows the operator the last line it was sent.
        /// </summary>
        /// <param name="argument">What follows <c>--initdb</c> on the command line.</param>
        /// <param name="log">Receives each line, and whether it is an error.</param>
        /// <returns>The process's exit code: 0 when the database is up to date.</returns>
        public static int Run(string argument, Action<string, bool> log)
        {
            DatabaseUpgradeInfo info;
            try
            {
                // Base64 of a file holding the DatabaseUpgradeInfo, or from installers before that, base64 of the
                // DatabaseUpgradeInfo json itself (connection string). Both are accepted.
                info = InstallerChildPayloadFile.ReadInitDbArgument(argument);
            }
            catch (FormatException)
            {
                log("Couldn't convert init param from base64; assuming the connection-string was sent in clear-text.", false);
                info = new DatabaseUpgradeInfo { ConnectionString = argument };
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log($"Couldn't read the database upgrade details the installer passed in a file: {ex.Message}", true);
                return 1;
            }

            string lastLine = null;
            try
            {
                DatabaseUpgrader.CheckDbUpgradedForInstaller(info, line => log(lastLine = line, false));
                return 0;
            }
            catch (Exception ex)
            {
                // Entity Framework can wrap the reason in an exception that only says how often it retried.
                var reason = ex.GetBaseException().Message.Replace("\r", string.Empty).Replace("\n", " ").Trim();
                if (reason != lastLine) log(reason, true);
                return 1;
            }
        }
    }
}
