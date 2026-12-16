// SPDX-License-Identifier: MIT
// The one startup line the plugin writes, kept pure so it can be tested.

using System;
using System.Globalization;

namespace UKMC.Plugin
{
    /// <summary>Formats the startup log line.</summary>
    public static class StartupReport
    {
        /// <summary>
        /// Describe the loaded plugin without any secret.
        ///
        /// The rendezvous token and the session id are deliberately absent: they are
        /// never logged, as docs/protocol.md requires.
        /// </summary>
        public static string Format(PluginOptions options)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            options.Validate();
            return PluginIdentity.Name + " " + PluginIdentity.Version
                + " loaded; protocol " + PluginIdentity.ProtocolRange
                + "; transport " + PluginOptions.TransportName(options.Transport)
                + "; control Horizon rendezvous"
                + "; handshake timeout " + options.HandshakeTimeoutMs.ToString(CultureInfo.InvariantCulture) + " ms";
        }
    }
}
