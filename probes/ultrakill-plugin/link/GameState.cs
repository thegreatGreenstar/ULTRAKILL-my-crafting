// SPDX-License-Identifier: MIT
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace UKMC.Link
{
    /// <summary>
    /// Reads V1's pose from the running game and shapes it as a version 1
    /// `state` message. The game types come from Assembly-CSharp; the members
    /// used here were checked against the local build.
    ///
    /// The wire wants Minecraft world blocks and degrees. ULTRAKILL uses two
    /// Unity units per Minecraft block, so positions and velocities divide by
    /// two. Rotation is the camera's Unity euler angles wrapped into the
    /// protocol ranges; the exact yaw sign convention is still provisional.
    /// </summary>
    internal static class GameState
    {
        private const float UnitsPerBlock = 2f;

        public static JObject Read(int worldId, ulong seq)
        {
            NewMovement player = MonoSingleton<NewMovement>.Instance;
            CameraController camera = MonoSingleton<CameraController>.Instance;
            if (player == null || camera == null || camera.cam == null || player.rb == null)
            {
                return null;
            }

            Transform view = camera.cam.transform;
            Vector3 eye = view.position / UnitsPerBlock;
            Vector3 euler = view.rotation.eulerAngles;
            float yaw = Wrap180(euler.y);
            float pitch = Mathf.Clamp(Wrap180(euler.x), -90f, 90f);
            float roll = Wrap180(euler.z);
            Vector3 feet = new Vector3(
                player.transform.position.x,
                player.playerCollider != null ? player.playerCollider.bounds.min.y : player.transform.position.y,
                player.transform.position.z) / UnitsPerBlock;
            Vector3 velocity = player.rb.velocity / UnitsPerBlock;
            bool grounded = player.gc != null && player.gc.onGround;

            return new JObject
            {
                ["t"] = "state",
                ["seq"] = seq,
                ["world_id"] = worldId,
                ["mode"] = "v1",
                ["pos"] = Array(eye),
                ["rot"] = Array(yaw, pitch, roll),
                ["fov"] = camera.cam.fieldOfView,
                ["feet"] = Array(feet),
                ["velocity"] = Array(velocity),
                ["on_ground"] = grounded,
            };
        }

        /// <summary>Names the game objects a null state read was missing.</summary>
        public static string Why()
        {
            NewMovement player = MonoSingleton<NewMovement>.Instance;
            CameraController camera = MonoSingleton<CameraController>.Instance;
            bool hasPlayer = player != null;
            bool hasCamera = camera != null;
            return "player=" + hasPlayer
                + " camera=" + hasCamera
                + " cam=" + (hasCamera && camera.cam != null)
                + " rb=" + (hasPlayer && player.rb != null)
                + " collider=" + (hasPlayer && player.playerCollider != null);
        }

        private static float Wrap180(float degrees)
        {
            degrees %= 360f;
            if (degrees > 180f)
            {
                degrees -= 360f;
            }
            else if (degrees < -180f)
            {
                degrees += 360f;
            }
            return degrees;
        }

        private static JArray Array(params float[] values)
        {
            var array = new JArray();
            foreach (float value in values)
            {
                array.Add(value);
            }
            return array;
        }

        private static JArray Array(Vector3 value)
        {
            return Array(value.x, value.y, value.z);
        }
    }
}
