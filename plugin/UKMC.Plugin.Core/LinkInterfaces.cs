// SPDX-License-Identifier: MIT
// The seams between the link loop and the game, so the loop is testable.

using System;
using UKMC.Protocol;

namespace UKMC.Plugin
{
    /// <summary>
    /// Injects the mod's logical input into the running game.
    ///
    /// The BepInEx host implements this with Unity's virtual keyboard and
    /// mouse. The link calls <see cref="Apply"/> only while focus and the V1
    /// mode allow input, and <see cref="ReleaseAll"/> on every edge that does
    /// not, including a disconnect.
    /// </summary>
    public interface IInputFeeder
    {
        /// <summary>Hold exactly the keys and buttons of this snapshot.</summary>
        void Apply(Input input);

        /// <summary>Release every key, button and axis.</summary>
        void ReleaseAll();

        /// <summary>Show or hide the pointer as the focus policy decides.</summary>
        void SetPointerVisible(bool visible);
    }

    /// <summary>
    /// Reads V1's pose and HUD from the running game on the main thread.
    ///
    /// Both methods return null when the game is not ready yet, for example
    /// during a scene load. The link then skips that tick instead of sending a
    /// partial snapshot.
    /// </summary>
    public interface IGameSnapshotSource
    {
        /// <summary>One `state` message for an open world, or null.</summary>
        State ReadState(uint worldId, ulong seq);

        /// <summary>One `hud` message, or null.</summary>
        Hud ReadHud(ulong seq);
    }

    /// <summary>Levelled logging without a dependency on BepInEx.</summary>
    public interface ILinkLog
    {
        void Info(string message);

        void Warning(string message);

        void Debug(string message);
    }

    /// <summary>The listener that discards every line.</summary>
    public sealed class NullLinkLog : ILinkLog
    {
        public static readonly NullLinkLog Instance = new NullLinkLog();

        public void Info(string message)
        {
        }

        public void Warning(string message)
        {
        }

        public void Debug(string message)
        {
        }
    }

    /// <summary>
    /// Receives the messages the link carries beyond input.
    ///
    /// The base class ignores everything, so a host overrides only what it
    /// uses. <see cref="ApplySwitch"/> is the one hook that must answer: the
    /// link waits for a <see cref="SwitchAck"/> that reports the mode actually
    /// applied.
    /// </summary>
    public class LinkListener
    {
        /// <summary>The handshake completed and normal messages may flow.</summary>
        public virtual void OnLinkReady(Welcome welcome)
        {
        }

        /// <summary>A world opened or replaced.</summary>
        public virtual void OnWorld(World world)
        {
        }

        /// <summary>The current world closed; the link stays open.</summary>
        public virtual void OnWorldClose(WorldClose close)
        {
        }

        /// <summary>The Minecraft player's position, look and sky light.</summary>
        public virtual void OnPlayer(Player player)
        {
        }

        /// <summary>
        /// The ULTRAKILL world objects to mirror, or null when there is nothing
        /// to send. Only asked on a link that negotiated protocol 2 or later.
        /// </summary>
        public virtual Effects ReadEffects(ulong seq)
        {
            return null;
        }

        /// <summary>Window and play focus changed. The policy has already been applied.</summary>
        public virtual void OnFocus(Focus focus)
        {
        }

        /// <summary>Either game's pause state changed.</summary>
        public virtual void OnPause(Pause pause)
        {
        }

        /// <summary>One binary block section payload, exactly as received.</summary>
        public virtual void OnSection(byte[] payload)
        {
        }

        /// <summary>Cached sections left the view.</summary>
        public virtual void OnSectionUnload(SectionUnload unload)
        {
        }

        /// <summary>A block id used by later sections.</summary>
        public virtual void OnBlockDef(BlockDef block)
        {
        }

        /// <summary>
        /// Apply a V1/Steve request and report what the input path did.
        ///
        /// The default acknowledges the request and changes nothing else.
        /// Returning <c>Ok = false</c> keeps the link in Steve mode, as
        /// docs/protocol.md requires.
        /// </summary>
        public virtual SwitchAck ApplySwitch(Switch request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            return new SwitchAck
            {
                Seq = request.Seq,
                V1 = request.V1,
                Ok = true,
            };
        }

        /// <summary>The link ended, gracefully or not, with a short reason.</summary>
        public virtual void OnLinkClosed(string reason)
        {
        }
    }
}
