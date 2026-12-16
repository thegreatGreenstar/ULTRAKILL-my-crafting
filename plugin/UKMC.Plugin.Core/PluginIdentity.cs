// SPDX-License-Identifier: MIT
// Stable identity of the ULTRAKILL plugin, shared by the BepInEx host and its tests.

using UKMC.Protocol;

namespace UKMC.Plugin
{
    /// <summary>Identity the BepInEx host registers and writes to the log.</summary>
    public static class PluginIdentity
    {
        /// <summary>BepInEx plugin GUID.</summary>
        public const string Id = "dev.ukmc.ultrakill";

        /// <summary>Human-readable plugin name.</summary>
        public const string Name = "UKMC ULTRAKILL plugin";

        /// <summary>Plugin version.</summary>
        public const string Version = "0.1.0";

        /// <summary>The protocol range this plugin speaks, as text for logs.</summary>
        public static string ProtocolRange
        {
            get { return VersionRange.Default.Min + ".." + VersionRange.Default.Max; }
        }
    }
}
