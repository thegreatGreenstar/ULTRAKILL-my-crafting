// SPDX-License-Identifier: MIT
// A bounded Harmony probe: it fires once and proves the patch chain reaches
// game code.

namespace UKMC.Plugin.BepInEx
{
    /// <summary>
    /// Postfix on the player movement update.
    ///
    /// NewMovement.Update runs every frame while a level is active, and the
    /// existing link probe uses the same target, so this is a reliable first
    /// call after the plugin has loaded. The postfix only records the first
    /// call: it changes no state and logs nothing per frame.
    /// </summary>
    internal static class NewMovementUpdatePatch
    {
        public static string Entry = "none";

        internal static void Prefix(NewMovement __instance)
        {
            if (UkmcPlugin.DevAutoPlayOn && __instance != null && __instance.rb != null && HandleInputsPatch.Calls % 60 == 0)
            {
                Entry = "v " + __instance.rb.velocity.ToString("0.0")
                    + ", pos " + __instance.rb.position.ToString("0.00")
                    + ", sleeping " + __instance.rb.IsSleeping()
                    + ", kinematic " + __instance.rb.isKinematic;
            }
        }

        internal static void Postfix()
        {
            UkmcPlugin.NoteHarmonyProbeFired();
            UkmcPlugin.Frame();
        }
    }

    /// <summary>
    /// Postfix on the camera's own late update, so a camera the Minecraft
    /// side owns is applied after the game has placed it, not before.
    /// </summary>
    /// <summary>Counts NewMovement.HandleInputs calls, the input path.</summary>
    internal static class HandleInputsPatch
    {
        public static int Calls;

        public static string Last = "none";

        internal static void Postfix(NewMovement __instance)
        {
            Calls++;
            if (UkmcPlugin.DevAutoPlayOn && __instance != null && __instance.rb != null && Calls % 60 == 0)
            {
                Last = "kinematic " + __instance.rb.isKinematic
                    + ", constraints " + __instance.rb.constraints
                    + ", falling " + __instance.falling
                    + ", sliding " + __instance.sliding
                    + ", activated " + __instance.activated
                    + ", gc onGround " + __instance.gc.onGround
                    + ", gc touching " + __instance.gc.touchingGround
                    + ", gc canJump " + __instance.gc.canJump
                    + ", jumping " + __instance.jumping
                    + ", boost " + MovePatch.FieldValue(__instance, "boostCharge")
                    + ", boostFlag " + __instance.boost
                    + ", pos " + __instance.rb.position.ToString("0.00")
                    + ", v " + __instance.rb.velocity.ToString("0.0");
            }
        }
    }

    /// <summary>
    /// Probes NewMovement.Move, the fixed-step body that assigns velocity.
    /// The call count proves Move runs at all (it is reached from
    /// FixedUpdate), and the logged fields are exactly the ones its ground
    /// branch reads, so a zero exit velocity with every condition green is
    /// visible instead of inferred.
    /// </summary>
    internal static class MovePatch
    {
        public static int Calls;

        public static string Last = "none";

        private static int slamSteps;
        private static int airSteps;
        private static float airStart;
        private static float airPeak;

        internal static void Prefix(NewMovement __instance, out string __state)
        {
            __state = UkmcPlugin.DevAutoPlayOn && __instance != null && __instance.rb != null
                ? "v " + __instance.rb.velocity.ToString("0.0")
                    + " pos " + __instance.rb.position.ToString("0.00")
                : "none";
        }

        internal static void Postfix(NewMovement __instance, string __state)
        {
            Calls++;
            if (__instance == null || __instance.rb == null)
            {
                return;
            }

            // A slam must end on ground contact; if heavyFall never clears,
            // the ground check never saw the section during the impact.
            if (__instance.gc != null && __instance.gc.heavyFall)
            {
                slamSteps++;
                if (slamSteps % 60 == 0)
                {
                    UkmcPlugin.Log.LogInfo(
                        "slam ongoing " + slamSteps
                        + ": v " + __instance.rb.velocity.ToString("0.0")
                        + ", onGround " + __instance.gc.onGround
                        + ", touching " + __instance.gc.touchingGround);
                }
            }
            else if (slamSteps > 0)
            {
                UkmcPlugin.Log.LogInfo(
                    "slam ended after " + slamSteps
                    + " steps: v " + __instance.rb.velocity.ToString("0.0")
                    + ", onGround " + __instance.gc.onGround);
                slamSteps = 0;
            }

            // Every jump arc, so normal ULTRAKILL and V1 mode can be compared
            // from the log: the step count and the peak height must line up.
            if (__instance.gc != null)
            {
                if (!__instance.gc.onGround)
                {
                    if (airSteps == 0)
                    {
                        airStart = __instance.rb.position.y;
                        airPeak = airStart;
                    }

                    airSteps++;
                    airPeak = UnityEngine.Mathf.Max(airPeak, __instance.rb.position.y);
                }
                else if (airSteps > 0)
                {
                    UkmcPlugin.Log.LogInfo(
                        "air time " + airSteps
                        + " steps, peak " + (airPeak - airStart).ToString("0.00")
                        + ", v1 mode " + UkmcPlugin.V1ModeOn);
                    airSteps = 0;
                }
            }

            if (UkmcPlugin.DevAutoPlayOn && Calls % 120 == 0)
            {
                Last = "in " + __state
                    + ", out v " + __instance.rb.velocity.ToString("0.0")
                    + " pos " + __instance.rb.position.ToString("0.00")
                    + ", inputDir " + FieldValue(__instance, "inputDir")
                    + ", onGround " + __instance.gc.onGround
                    + ", jumping " + __instance.jumping
                    + ", falling " + __instance.falling
                    + ", friction " + FieldValue(__instance, "friction")
                    + ", walkSpeed " + FieldValue(__instance, "walkSpeed")
                    + ", sleeping " + __instance.rb.IsSleeping()
                    + ", detect " + __instance.rb.detectCollisions
                    + ", mass " + __instance.rb.mass.ToString("0.0")
                    + ", drag " + __instance.rb.drag.ToString("0.0")
                    + ", gravity " + __instance.rb.useGravity
                    + ", interp " + __instance.rb.interpolation
                    + ", ccd " + __instance.rb.collisionDetectionMode
                    + ", colliders " + Colliders(__instance)
                    + ", timeScale " + UnityEngine.Time.timeScale
                    + ", dt " + UnityEngine.Time.deltaTime.ToString("0.000");
            }
        }

        private static string Colliders(NewMovement movement)
        {
            UnityEngine.Collider[] colliders = movement.GetComponentsInChildren<UnityEngine.Collider>();
            string text = "";
            foreach (UnityEngine.Collider collider in colliders)
            {
                text += collider.GetType().Name + ":" + collider.enabled + ":" + collider.isTrigger + ";";
            }

            return text;
        }

        internal static string FieldValue(NewMovement movement, string name)
        {
            System.Reflection.FieldInfo field = HarmonyLib.AccessTools.Field(typeof(NewMovement), name);
            if (field == null)
            {
                return "?";
            }

            object value = field.GetValue(movement);
            if (value is UnityEngine.Vector3 vector)
            {
                return vector.ToString("0.00");
            }

            return value is float number ? number.ToString("0.00") : "" + value;
        }
    }

    /// <summary>
    /// A contact probe attached to V1: it records what the body actually
    /// touches during the physics step, so a velocity that disappears
    /// between fixed steps is explained by contacts rather than guessed.
    /// </summary>
    internal sealed class ContactProbe : UnityEngine.MonoBehaviour
    {
        public static string Last = "none";

        private int frames;

        private void OnCollisionStay(UnityEngine.Collision collision)
        {
            frames++;
            if (frames % 120 == 0 && collision.contactCount > 0)
            {
                string text = collision.collider.name
                    + " layer " + collision.collider.gameObject.layer
                    + " n " + collision.contactCount + ":";
                int count = UnityEngine.Mathf.Min(collision.contactCount, 6);
                for (int index = 0; index < count; index++)
                {
                    UnityEngine.ContactPoint point = collision.GetContact(index);
                    text += " [" + point.normal.ToString("0.0")
                        + " @" + point.point.ToString("0.0") + "]";
                }

                Last = text;
            }
        }

        private void OnCollisionEnter(UnityEngine.Collision collision)
        {
            Last = "enter " + collision.collider.name + " layer " + collision.collider.gameObject.layer;
        }
    }

    internal static class CameraLateUpdatePatch
    {
        internal static void Postfix()
        {
            UkmcPlugin.FollowCamera();
        }
    }
}
