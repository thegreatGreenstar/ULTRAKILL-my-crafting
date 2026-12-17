// SPDX-License-Identifier: MIT
// Routes the link's levelled log lines to BepInEx.

using BepInEx.Logging;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>The link's log lines, at BepInEx's levels.</summary>
    internal sealed class BepInExLinkLog : ILinkLog
    {
        private readonly ManualLogSource log;

        public BepInExLinkLog(ManualLogSource log)
        {
            this.log = log;
        }

        public void Info(string message)
        {
            this.log.LogInfo(message);
        }

        public void Warning(string message)
        {
            this.log.LogWarning(message);
        }

        public void Debug(string message)
        {
            this.log.LogDebug(message);
        }
    }
}
