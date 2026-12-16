// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace UKMC.Link
{
    /// <summary>
    /// Observes the attack methods of the five weapon slots. Each postfix only
    /// logs, so the game behaves exactly as it does without the probe. The
    /// revolver's click paths are separate classes so one renamed method does
    /// not hide the others.
    /// </summary>
    internal static class AttackPatches
    {
        public static void Apply()
        {
            Try(typeof(WeaponShootPatch), "weapon Shoot methods");
            Try(typeof(RevolverClickPatch), "Revolver.Click");
            Try(typeof(RevolverInstaClickPatch), "Revolver.InstaClick");
        }

        private static void Try(Type type, string name)
        {
            try
            {
                Harmony.CreateAndPatchAll(type, null);
                LinkPlugin.Proof("attack observer patched " + name);
                LinkPlugin.Log.LogInfo("attack observer patched " + name);
            }
            catch (Exception error)
            {
                LinkPlugin.Proof("attack observer failed " + name + ": " + error.Message);
                LinkPlugin.Log.LogWarning("attack observer failed " + name + ": " + error.Message);
            }
        }
    }

    [HarmonyPatch]
    internal static class WeaponShootPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            (Type type, string name)[] targets =
            {
                (typeof(Revolver), "Shoot"),
                (typeof(Shotgun), "Shoot"),
                (typeof(Nailgun), "Shoot"),
                (typeof(Railcannon), "Shoot"),
                (typeof(RocketLauncher), "Shoot"),
            };
            foreach ((Type type, string name) in targets)
            {
                MethodBase method = AccessTools.Method(type, name);
                if (method != null)
                {
                    yield return method;
                }
            }
        }

        private static void Postfix(MethodBase __originalMethod)
        {
            string name = __originalMethod.DeclaringType?.Name + "." + __originalMethod.Name;
            LinkPlugin.Proof("attack fired: " + name);
            LinkPlugin.Log.LogInfo("attack fired: " + name);
        }
    }

    [HarmonyPatch(typeof(Revolver), "Click")]
    internal static class RevolverClickPatch
    {
        private static void Postfix()
        {
            LinkPlugin.Proof("attack fired: Revolver.Click");
            LinkPlugin.Log.LogInfo("attack fired: Revolver.Click");
        }
    }

    [HarmonyPatch(typeof(Revolver), "InstaClick")]
    internal static class RevolverInstaClickPatch
    {
        private static void Postfix()
        {
            LinkPlugin.Proof("attack fired: Revolver.InstaClick");
            LinkPlugin.Log.LogInfo("attack fired: Revolver.InstaClick");
        }
    }
}
