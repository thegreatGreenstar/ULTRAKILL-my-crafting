// SPDX-License-Identifier: MIT
// The closed string sets of protocol version 1.
//
// Unknown values are protocol errors, so every parse returns `null` for an
// unknown wire name and the caller reports `bad_message`.

namespace UKMC.Protocol
{
    /// <summary>Frame transport requested in `hello` and chosen in `welcome`.</summary>
    public enum Transport
    {
        Shm,
        Tcp,
    }

    /// <summary>Active V1/Steve mode.</summary>
    public enum WorldMode
    {
        V1,
        Steve,
    }

    /// <summary>Collision shape class of a block id.</summary>
    public enum BlockShape
    {
        Empty,
        Cube,
        Slab,
        Stairs,
        Fence,
        Custom,
    }

    /// <summary>Why the mod asked for a mode.</summary>
    public enum SwitchReason
    {
        LinkReady,
        Toggle,
        Fallback,
    }

    /// <summary>Why the mod released all virtual input.</summary>
    public enum ResetReason
    {
        FocusLost,
        ScreenOpen,
        SwitchToSteve,
        WorldUnload,
        LinkReady,
        Shutdown,
    }

    /// <summary>Held logical action names. This is the closed version 1 set.</summary>
    public enum Action
    {
        // Movement.
        Forward,
        Back,
        Left,
        Right,
        Jump,
        Dash,
        Slide,
        Slam,
        // Weapons.
        Fire,
        AltFire,
        WeaponNext,
        WeaponPrev,
        Weapon1,
        Weapon2,
        Weapon3,
        Weapon4,
        Weapon5,
        Weapon6,
        // Arms and interaction.
        Punch,
        PunchFeedbacker,
        PunchKnuckleblaster,
        ArmNext,
        Hook,
        Parry,
        Interact,
    }

    /// <summary>Wire names of the `shm`/`tcp` transport set.</summary>
    public static class TransportWire
    {
        public static string ToWireName(this Transport value)
        {
            switch (value)
            {
                case Transport.Shm: return "shm";
                case Transport.Tcp: return "tcp";
                default: return null;
            }
        }

        public static Transport? ParseWire(string name)
        {
            switch (name)
            {
                case "shm": return Transport.Shm;
                case "tcp": return Transport.Tcp;
                default: return null;
            }
        }
    }

    /// <summary>Wire names of the `v1`/`steve` mode set.</summary>
    public static class WorldModeWire
    {
        public static string ToWireName(this WorldMode value)
        {
            switch (value)
            {
                case WorldMode.V1: return "v1";
                case WorldMode.Steve: return "steve";
                default: return null;
            }
        }

        public static WorldMode? ParseWire(string name)
        {
            switch (name)
            {
                case "v1": return WorldMode.V1;
                case "steve": return WorldMode.Steve;
                default: return null;
            }
        }
    }

    /// <summary>Wire names of the block collision shape classes.</summary>
    public static class BlockShapeWire
    {
        public static string ToWireName(this BlockShape value)
        {
            switch (value)
            {
                case BlockShape.Empty: return "empty";
                case BlockShape.Cube: return "cube";
                case BlockShape.Slab: return "slab";
                case BlockShape.Stairs: return "stairs";
                case BlockShape.Fence: return "fence";
                case BlockShape.Custom: return "custom";
                default: return null;
            }
        }

        public static BlockShape? ParseWire(string name)
        {
            switch (name)
            {
                case "empty": return BlockShape.Empty;
                case "cube": return BlockShape.Cube;
                case "slab": return BlockShape.Slab;
                case "stairs": return BlockShape.Stairs;
                case "fence": return BlockShape.Fence;
                case "custom": return BlockShape.Custom;
                default: return null;
            }
        }
    }

    /// <summary>Wire names of the switch request reasons.</summary>
    public static class SwitchReasonWire
    {
        public static string ToWireName(this SwitchReason value)
        {
            switch (value)
            {
                case SwitchReason.LinkReady: return "link_ready";
                case SwitchReason.Toggle: return "toggle";
                case SwitchReason.Fallback: return "fallback";
                default: return null;
            }
        }

        public static SwitchReason? ParseWire(string name)
        {
            switch (name)
            {
                case "link_ready": return SwitchReason.LinkReady;
                case "toggle": return SwitchReason.Toggle;
                case "fallback": return SwitchReason.Fallback;
                default: return null;
            }
        }
    }

    /// <summary>Wire names of the input reset reasons.</summary>
    public static class ResetReasonWire
    {
        public static string ToWireName(this ResetReason value)
        {
            switch (value)
            {
                case ResetReason.FocusLost: return "focus_lost";
                case ResetReason.ScreenOpen: return "screen_open";
                case ResetReason.SwitchToSteve: return "switch_to_steve";
                case ResetReason.WorldUnload: return "world_unload";
                case ResetReason.LinkReady: return "link_ready";
                case ResetReason.Shutdown: return "shutdown";
                default: return null;
            }
        }

        public static ResetReason? ParseWire(string name)
        {
            switch (name)
            {
                case "focus_lost": return ResetReason.FocusLost;
                case "screen_open": return ResetReason.ScreenOpen;
                case "switch_to_steve": return ResetReason.SwitchToSteve;
                case "world_unload": return ResetReason.WorldUnload;
                case "link_ready": return ResetReason.LinkReady;
                case "shutdown": return ResetReason.Shutdown;
                default: return null;
            }
        }
    }

    /// <summary>Wire names of the closed action set.</summary>
    public static class ActionWire
    {
        public static string ToWireName(this Action value)
        {
            switch (value)
            {
                case Action.Forward: return "forward";
                case Action.Back: return "back";
                case Action.Left: return "left";
                case Action.Right: return "right";
                case Action.Jump: return "jump";
                case Action.Dash: return "dash";
                case Action.Slide: return "slide";
                case Action.Slam: return "slam";
                case Action.Fire: return "fire";
                case Action.AltFire: return "alt_fire";
                case Action.WeaponNext: return "weapon_next";
                case Action.WeaponPrev: return "weapon_prev";
                case Action.Weapon1: return "weapon_1";
                case Action.Weapon2: return "weapon_2";
                case Action.Weapon3: return "weapon_3";
                case Action.Weapon4: return "weapon_4";
                case Action.Weapon5: return "weapon_5";
                case Action.Weapon6: return "weapon_6";
                case Action.Punch: return "punch";
                case Action.PunchFeedbacker: return "punch_feedbacker";
                case Action.PunchKnuckleblaster: return "punch_knuckleblaster";
                case Action.ArmNext: return "arm_next";
                case Action.Hook: return "hook";
                case Action.Parry: return "parry";
                case Action.Interact: return "interact";
                default: return null;
            }
        }

        public static Action? ParseWire(string name)
        {
            switch (name)
            {
                case "forward": return Action.Forward;
                case "back": return Action.Back;
                case "left": return Action.Left;
                case "right": return Action.Right;
                case "jump": return Action.Jump;
                case "dash": return Action.Dash;
                case "slide": return Action.Slide;
                case "slam": return Action.Slam;
                case "fire": return Action.Fire;
                case "alt_fire": return Action.AltFire;
                case "weapon_next": return Action.WeaponNext;
                case "weapon_prev": return Action.WeaponPrev;
                case "weapon_1": return Action.Weapon1;
                case "weapon_2": return Action.Weapon2;
                case "weapon_3": return Action.Weapon3;
                case "weapon_4": return Action.Weapon4;
                case "weapon_5": return Action.Weapon5;
                case "weapon_6": return Action.Weapon6;
                case "punch": return Action.Punch;
                case "punch_feedbacker": return Action.PunchFeedbacker;
                case "punch_knuckleblaster": return Action.PunchKnuckleblaster;
                case "arm_next": return Action.ArmNext;
                case "hook": return Action.Hook;
                case "parry": return Action.Parry;
                case "interact": return Action.Interact;
                default: return null;
            }
        }
    }
}
