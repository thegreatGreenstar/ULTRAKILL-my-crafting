// SPDX-License-Identifier: MIT
// The Unity end of the block world: drains meshed sections into
// MeshColliders at a frame budget and keeps the objects in step with the link.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using UKMC.Plugin.Core;
using UKMC.Protocol;
using UnityEngine;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>Feeds the world messages from the link thread into the model.</summary>
    internal sealed class BlockWorldListener : LinkListener
    {
        private readonly UnityBlockWorld owner;

        public BlockWorldListener(UnityBlockWorld owner)
        {
            this.owner = owner;
        }

        private BlockWorld World
        {
            get { return this.owner.World; }
        }

        public override void OnWorld(World world)
        {
            this.World.Open(world);
        }

        public override void OnWorldClose(WorldClose close)
        {
            this.World.Close(close);
        }

        public override void OnPlayer(Player player)
        {
            this.World.MovePlayer(player);
        }

        public override Effects ReadEffects(ulong seq)
        {
            return this.owner.ReadEffects(seq);
        }

        public override void OnPause(Pause pause)
        {
            // The link thread must not touch Unity game objects, so the
            // pause is queued and applied from the plugin's update.
            UkmcPlugin.RequestPause(pause.Paused);
        }

        public override void OnBlockDef(BlockDef block)
        {
            this.World.Define(block);
        }

        public override void OnSection(byte[] payload)
        {
            this.World.AddSection(payload);
        }

        public override void OnSectionUnload(SectionUnload unload)
        {
            this.World.Unload(unload);
        }
    }

    /// <summary>
    /// Owns one GameObject and MeshCollider per section. Drain runs on the
    /// main thread from Plugin.Frame, meshes nearest-first inside a budget,
    /// and keeps the old collider in place until the new mesh is ready.
    /// </summary>
    internal sealed class UnityBlockWorld
    {
        /// <summary>ULTRAKILL's environment layer, the one V1 collides with.</summary>
        public const int EnvironmentLayer = 8;

        public const float FrameBudgetMs = 4f;

        /// <summary>Whether a pairing exists.</summary>
        public bool Anchored
        {
            get { return this.anchor.IsSet; }
        }

        /// <summary>The block and section model behind the link messages.</summary>
        internal BlockWorld World
        {
            get { return this.world; }
        }

        /// <summary>One effect snapshot for the link, or null when there is nothing to mirror.</summary>
        internal Effects ReadEffects(ulong seq)
        {
            return WorldEffects.Read(this, seq, this.world.WorldId);
        }

        /// <summary>Whether V1 is currently frozen waiting for the ground section to place.</summary>
        public bool IsHolding
        {
            get { return this.held; }
        }

        /// <summary>Horizon's last reported render rate in frames per second, or 0 if unknown.</summary>
        public int HorizonRenderFps
        {
            get { return this.world.HorizonRenderFps; }
        }

        /// <summary>
        /// A ULTRAKILL position in Minecraft coordinates through the pairing,
        /// or null before one exists. The anchor itself mirrors x.
        /// </summary>
        public Vector3? MapToMinecraft(Vector3 position)
        {
            if (!this.anchor.IsSet)
            {
                return null;
            }

            double bx, by, bz;
            this.anchor.Unmap(position.x, position.y, position.z, out bx, out by, out bz);
            return new Vector3((float)bx, (float)by, (float)bz);
        }

        private readonly BlockWorld world = new BlockWorld();

        // Not readonly: BlockAnchor is a mutable struct, and a readonly field
        // would make every Set/Clear call mutate a thrown-away copy.
        private BlockAnchor anchor = new BlockAnchor();
        private readonly Dictionary<SectionKey, SectionObject> objects =
            new Dictionary<SectionKey, SectionObject>();
        private uint shownWorld;
        private int placed;
        private float nextReport;
        private float nextAnchorLog;
        private float nextGroundLog;
        private float nextMapLog;
        private float holdUntil;
        private bool held;
        private bool holdDone;
        private float holdDeadline;
        private char holdBelow;
        private RigidbodyConstraints savedConstraints;
        private Vector3 savedVelocity;
        private bool reanchor;
        private float pairV1Y;
        private float pairMcY;
        private readonly RaycastHit[] hitBuffer = new RaycastHit[32];

        /// <summary>Section colliders whose mesh changed since the last ground recheck.</summary>
        private readonly List<Collider> rebuilt = new List<Collider>();

        private readonly Collider[] overlap = new Collider[32];

        private readonly RaycastHit[] capsuleHits = new RaycastHit[16];

        /// <summary>Recent sections whose mesh came out empty, for diagnostics.</summary>
        private readonly HashSet<SectionKey> emptyMeshes = new HashSet<SectionKey>();

        private bool hasLastCenter;
        private int liftProbe;
        private Vector3 lastCenter;
        private readonly ClipTracker clip = new ClipTracker();
        private Vector3 lastClipCenter;
        private readonly MoveWatch move = new MoveWatch();
        private float nextLiftTime;

        /// <summary>How far past the capsule a stale ground check still counts.</summary>
        private const float GroundSlack = 0.1f;

        /// <summary>Seconds between two lifts, so a bad surface cannot climb.</summary>
        private const float LiftCooldown = 0.5f;

        /// <summary>GroundCheckGroup's private list of checks, as upstream reads it.</summary>
        private static readonly HarmonyLib.AccessTools.FieldRef<GroundCheckGroup, List<GroundCheck>> GroundChecks =
            HarmonyLib.AccessTools.FieldRefAccess<GroundCheckGroup, List<GroundCheck>>("instances");

        public LinkListener Listener
        {
            get { return new BlockWorldListener(this); }
        }

        /// <summary>
        /// Re-pair the puppet with V1 on the next drain. Walking in Steve
        /// mode moves the puppet away from the last pairing, so the streamed
        /// world would map far from V1 when the mode changes.
        /// </summary>
        public void RequestReanchor()
        {
            this.reanchor = true;
        }

        /// <summary>
        /// Diagnostic for the arena work: what is under V1 right now? Logs
        /// the down ray, our sections on it and at the feet, and the nearest
        /// section, once per 5 s.
        /// </summary>
        public void ReportGroundUnderV1()
        {
            if (!UkmcPlugin.DevDiagnosticsOn)
            {
                return;
            }

            if (Time.realtimeSinceStartup < this.nextGroundLog)
            {
                return;
            }

            NewMovement v1 = MonoSingleton<NewMovement>.Instance;
            if (v1 == null)
            {
                return;
            }

            this.nextGroundLog = Time.realtimeSinceStartup + 5f;
            Vector3 origin = v1.transform.position;
            float feetY = origin.y;
            float headY = origin.y + 2f;
            float distance = 3f;
            if (v1.playerCollider != null)
            {
                Bounds bounds = v1.playerCollider.bounds;
                origin = bounds.center;
                feetY = bounds.min.y;
                headY = bounds.max.y;
                distance = bounds.extents.y + 2f;
            }

            string surface = "none";
            RaycastHit[] down = Physics.RaycastAll(
                new Vector3(origin.x, headY + 0.5f, origin.z),
                Vector3.down,
                headY + 0.5f - feetY + 2.5f,
                ~0,
                QueryTriggerInteraction.Ignore);
            foreach (RaycastHit hit in down)
            {
                if (hit.collider.GetComponent<UkmcSection>() != null)
                {
                    surface = hit.point.y.ToString("0.00");
                    break;
                }
            }

            RaycastHit[] hits = Physics.RaycastAll(
                origin, Vector3.down, distance, ~0, QueryTriggerInteraction.Ignore);
            int onRay = 0;
            string nearest = "no hits";
            float best = float.MaxValue;
            foreach (RaycastHit hit in hits)
            {
                if (hit.collider.GetComponent<UkmcSection>() != null)
                {
                    onRay++;
                }

                if (hit.distance < best)
                {
                    best = hit.distance;
                    nearest = hit.collider.name + " at " + hit.distance.ToString("0.0");
                }
            }

            int atFeet = 0;
            Collider[] overlap = Physics.OverlapBox(
                new Vector3(origin.x, feetY + 0.1f, origin.z),
                new Vector3(0.4f, 0.2f, 0.4f),
                Quaternion.identity,
                ~0,
                QueryTriggerInteraction.Ignore);
            foreach (Collider collider in overlap)
            {
                if (collider.GetComponent<UkmcSection>() != null)
                {
                    atFeet++;
                }
            }

            string section = "none";
            float bestSection = float.MaxValue;
            foreach (SectionObject entry in this.objects.Values)
            {
                if (entry.Go == null)
                {
                    continue;
                }

                float distanceTo = Vector3.Distance(origin, entry.Go.transform.position);
                if (distanceTo < bestSection)
                {
                    bestSection = distanceTo;
                    section = entry.Go.transform.position.y.ToString("0.0") + " at " + distanceTo.ToString("0.0")
                        + " (" + (entry.Mesh.triangles.Length / 3) + " tris)";
                }
            }

            double[] player = this.world.PlayerPos;
            CapsuleCollider capsule = v1.playerCollider as CapsuleCollider;
            int contacts = 0;
            int ours = 0;
            string others = string.Empty;
            if (capsule != null)
            {
                Vector3 p1 = new Vector3(origin.x, feetY + capsule.radius, origin.z);
                Vector3 p2 = new Vector3(origin.x, headY - capsule.radius, origin.z);
                contacts = Physics.OverlapCapsuleNonAlloc(
                    p1,
                    p2,
                    capsule.radius + 0.02f,
                    this.overlap,
                    ~0,
                    QueryTriggerInteraction.Ignore);
                for (int index = 0; index < contacts; index++)
                {
                    if (this.IsBlocks(this.overlap[index]))
                    {
                        ours++;
                    }
                    else if (others.Length < 70)
                    {
                        others += this.overlap[index].name + " ";
                    }
                }
            }

            double bx = 0;
            double by = 0;
            double bz = 0;
            bool anchored = this.anchor.IsSet;
            if (anchored)
            {
                this.anchor.Unmap(origin.x, feetY, origin.z, out bx, out by, out bz);
            }

            UkmcPlugin.Log.LogInfo(
                "ground check: feet " + feetY.ToString("0.00")
                + ", head " + headY.ToString("0.00")
                + ", at " + origin.x.ToString("0.00") + " " + origin.z.ToString("0.00")
                + ", rb v " + (v1.rb != null ? v1.rb.velocity.ToString("0.0") : "none")
                + ", section top " + surface
                + ", pair v1 " + this.pairV1Y.ToString("0.0") + " mc " + this.pairMcY.ToString("0.0")
                + ", mc y now " + (player != null ? player[1].ToString("0.0") : "none")
                + ", at feet " + atFeet
                + ", capsule ours " + ours + " others " + (others.Length == 0 ? "none" : others)
                + ", sections on ray " + onRay
                + ", ray hits " + hits.Length + " (" + nearest + ")"
                + ", nearest section " + section
                + ", fps " + (Time.smoothDeltaTime > 0f ? (1f / Time.smoothDeltaTime).ToString("0.0") : "?")
                + ", boost " + MovePatch.FieldValue(v1, "boostCharge")
                + ", boostFlag " + v1.boost
                + ", dodge " + (MonoSingleton<InputManager>.Instance != null && MonoSingleton<InputManager>.Instance.InputSource != null
                    ? MonoSingleton<InputManager>.Instance.InputSource.Dodge.ReadValue<float>().ToString("0.0")
                    : "none")
                + ", column " + (anchored ? this.Column(bx, by, bz) : "none")
                + ", puppet column " + (player != null ? this.Column(player[0], player[1], player[2]) : "none"));

            if (UkmcPlugin.DevAutoPlayOn && headY - feetY < 2f && anchored)
            {
                string path = System.IO.Path.Combine(
                    Application.persistentDataPath, "ukmc-dump.txt");
                System.IO.File.WriteAllText(
                    path,
                    this.world.Dump(
                        (int)Math.Floor(bx), (int)Math.Floor(by), (int)Math.Floor(bz), 10));
                UkmcPlugin.Log.LogInfo("dumped the blocks around V1 to " + path);
            }
        }

        /// <summary>
        /// The block column at the mapped position, from dy -3 to +6, with
        /// the mapped block itself in brackets: # is a full block, + a solid
        /// shape, . open and ? unloaded. It shows whether V1 rests on a
        /// surface or sits inside one.
        /// </summary>
        private string Column(double bx, double by, double bz)
        {
            int x = (int)Math.Floor(bx);
            int y = (int)Math.Floor(by);
            int z = (int)Math.Floor(bz);
            var text = new System.Text.StringBuilder();
            for (int dy = -3; dy <= 6; dy++)
            {
                char mark = this.world.Mark(x, y + dy, z);
                if (dy == 0)
                {
                    text.Append('[').Append(mark).Append(']');
                }
                else
                {
                    text.Append(mark);
                }
            }

            return "y" + y + " " + text;
        }

        /// <summary>
        /// The ground safety nets, ported from upstream's BlockWorld: a ground
        /// check whose blocks were rebuilt is re-evaluated, a touching check is
        /// re-tested against the capsule each frame, and V1 is lifted out of a
        /// section it ended up inside.
        /// </summary>
        public void GroundNets(bool v1Mode)
        {
            NewMovement v1 = v1Mode ? MonoSingleton<NewMovement>.Instance : null;
            this.RecheckGround(v1);
            if (v1 == null)
            {
                this.ReleaseHold(MonoSingleton<NewMovement>.Instance);
                this.hasLastCenter = false;
                this.move.Reset();
                return;
            }

            this.CatchFastFall(v1);
            this.KeepGroundHonest(v1);
            this.HoldForStreaming(v1);
            this.LiftOutOfBlocks(v1);
            this.WatchMove(v1);
            this.LogMapping(v1);
        }

        /// <summary>
        /// One stable line tying the puppet's block to the section that
        /// should hold V1 and to V1 itself: where the puppet's block maps in
        /// Unity, where the ground section object actually sits (or that it
        /// is missing), V1's feet and the feet overlap result. Sampled once a
        /// second from persistent state, not from a transient event.
        /// </summary>
        private void LogMapping(NewMovement v1)
        {
            if (!UkmcPlugin.DevDiagnosticsOn)
            {
                return;
            }

            if (Time.realtimeSinceStartup < this.nextMapLog)
            {
                return;
            }

            this.nextMapLog = Time.realtimeSinceStartup + 1f;
            double[] player = this.world.PlayerPos;
            if (player == null || !this.anchor.IsSet || v1 == null || v1.playerCollider == null)
            {
                return;
            }

            int px = (int)Math.Floor(player[0]);
            int py = (int)Math.Floor(player[1]);
            int pz = (int)Math.Floor(player[2]);
            var groundKey = new SectionKey(px >> 4, (py - 1) >> 4, pz >> 4);
            SectionObject entry = null;
            this.objects.TryGetValue(groundKey, out entry);
            float gx, gy, gz;
            this.anchor.Map(px, py, pz, out gx, out gy, out gz);
            Bounds bounds = v1.playerCollider.bounds;
            UkmcPlugin.Log.LogInfo(
                "mapping check: puppet block " + px + " " + py + " " + pz
                + " maps to " + gx.ToString("0.0") + " " + gy.ToString("0.0") + " " + gz.ToString("0.0")
                + ", ground section " + groundKey + " "
                + (entry != null && entry.Go != null
                    ? "placed at " + entry.Go.transform.position.ToString("0.0")
                    : "missing, data " + this.world.HasSection(groundKey)
                        + ", pending " + this.world.IsPending(groundKey)
                        + " of " + this.world.PendingCount)
                + ", v1 feet " + bounds.min.y.ToString("0.00")
                + " at " + bounds.center.x.ToString("0.0") + " " + bounds.center.z.ToString("0.0")
                + ", under feet " + (this.SectionUnderFeet(v1) ? "section" : "none")
                + ", empty before " + this.emptyMeshes.Contains(groundKey));
        }

        /// <summary>
        /// Right after a pairing, hold V1 still with a Rigidbody freeze
        /// (upstream's Arena.Freeze does the same) until the section under it
        /// is placed, or until the block data says it is standing over open
        /// air. Nothing here writes the game's ground flags: the real
        /// collider decides those, which keeps jump, dash, slide and slam
        /// untouched.
        /// </summary>
        private void HoldForStreaming(NewMovement player)
        {
            if (player == null || player.rb == null)
            {
                return;
            }

            if (!this.held)
            {
                if (!this.anchor.IsSet || this.holdDone)
                {
                    return;
                }

                Bounds start = player.playerCollider != null
                    ? player.playerCollider.bounds
                    : default(Bounds);
                double bx, by, bz;
                this.anchor.Unmap(start.center.x, start.min.y - 0.1f, start.center.z, out bx, out by, out bz);
                this.holdBelow = this.world.Mark(
                    (int)Math.Floor(bx), (int)Math.Floor(by), (int)Math.Floor(bz));
                if (this.holdBelow == '.')
                {
                    // The pairing is over open air: midair in Minecraft is
                    // midair here, so V1 falls from the first frame.
                    this.holdDone = true;
                    return;
                }

                this.held = true;
                this.holdDeadline = Time.realtimeSinceStartup + 10f;
                // Never snapshot FreezeAll as the restore target (for example
                // if a previous hold was interrupted by a reanchor). Always
                // start a fresh pairing stationary so stale void-fall velocity
                // from Steve mode never slams V1 into the Minecraft floor.
                this.savedConstraints = player.rb.constraints == RigidbodyConstraints.FreezeAll
                    ? RigidbodyConstraints.FreezeRotation
                    : player.rb.constraints;
                this.savedVelocity = Vector3.zero;
                player.rb.velocity = Vector3.zero;
                player.rb.constraints = RigidbodyConstraints.FreezeAll;
                UkmcPlugin.Log.LogInfo(
                    "ground: holding V1 until its section is placed, below " + this.holdBelow);
                return;
            }

            bool placed = this.SectionUnderFeet(player);
            if (!placed && Time.realtimeSinceStartup < this.holdDeadline)
            {
                return;
            }

            this.ReleaseHold(player);
            this.holdDone = true;
            UkmcPlugin.Log.LogInfo(
                "ground: released V1, section placed " + placed + ", below " + this.holdBelow);
        }

        private void ReleaseHold(NewMovement player)
        {
            if (!this.held)
            {
                return;
            }

            this.held = false;
            if (player != null && player.rb != null)
            {
                player.rb.constraints = this.savedConstraints == RigidbodyConstraints.FreezeAll
                    ? RigidbodyConstraints.FreezeRotation
                    : this.savedConstraints;
                player.rb.velocity = this.savedVelocity;
            }
        }

        private bool SectionUnderFeet(NewMovement player)
        {
            if (player.playerCollider == null)
            {
                return false;
            }

            Bounds bounds = player.playerCollider.bounds;
            int count = Physics.OverlapBoxNonAlloc(
                new Vector3(bounds.center.x, bounds.min.y, bounds.center.z),
                new Vector3(0.35f, 0.25f, 0.35f),
                this.overlap,
                Quaternion.identity,
                ~0,
                QueryTriggerInteraction.Ignore);
            for (int index = 0; index < count; index++)
            {
                if (this.IsBlocks(this.overlap[index]))
                {
                    return true;
                }
            }

            int rayCount = Physics.RaycastNonAlloc(
                bounds.center,
                Vector3.down,
                this.hitBuffer,
                bounds.extents.y + 0.5f,
                ~0,
                QueryTriggerInteraction.Ignore);
            for (int index = 0; index < rayCount; index++)
            {
                if (this.IsBlocks(this.hitBuffer[index].collider))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// A slam moves V1 about a block per physics step, more than a thin
        /// mesh surface stops, so a fast fall is swept from the previous
        /// capsule and clamped to the first section it would cross.
        /// </summary>
        private void CatchFastFall(NewMovement player)
        {
            CapsuleCollider capsule = player.playerCollider as CapsuleCollider;
            if (capsule == null || player.rb == null)
            {
                return;
            }

            Vector3 centre = capsule.bounds.center;
            if (this.hasLastCenter)
            {
                Vector3 delta = centre - this.lastCenter;
                if (delta.y < -0.5f)
                {
                    float distance = delta.magnitude;
                    Vector3 direction = delta / distance;
                    float half = Mathf.Max(0f, capsule.height * 0.5f - capsule.radius);
                    Vector3 bottom = this.lastCenter - Vector3.up * half;
                    Vector3 top = this.lastCenter + Vector3.up * half;
                    int count = Physics.CapsuleCastNonAlloc(
                        bottom,
                        top,
                        capsule.radius * 0.95f,
                        direction,
                        this.capsuleHits,
                        distance + 0.05f,
                        ~0,
                        QueryTriggerInteraction.Ignore);
                    float closest = float.MaxValue;
                    float surface = 0f;
                    Collider first = null;
                    for (int index = 0; index < count; index++)
                    {
                        RaycastHit hit = this.capsuleHits[index];
                        // V1's own capsule is hit at zero distance; only the
                        // world in front of it decides the clamp.
                        if (hit.collider == null || this.IsOwnCollider(hit.collider))
                        {
                            continue;
                        }

                        if (hit.distance < closest)
                        {
                            closest = hit.distance;
                            surface = hit.point.y;
                            first = hit.collider;
                        }
                    }

                    if (first != null && this.IsBlocks(first))
                    {
                        float raise = surface - capsule.bounds.min.y + 0.02f;
                        if (raise > 0f)
                        {
                            Vector3 position = player.transform.position + Vector3.up * raise;
                            player.transform.position = position;
                            player.rb.position = position;
                            Vector3 velocity = player.rb.velocity;
                            player.rb.velocity = new Vector3(velocity.x, 0f, velocity.z);
                            UkmcPlugin.Log.LogInfo(
                                "ground: caught V1 crossing a section, raised "
                                + raise.ToString("0.00"));
                        }
                    }
                }
            }

            this.lastCenter = centre;
            this.hasLastCenter = true;
        }

        public void RecheckGround(NewMovement player)
        {
            if (this.rebuilt.Count == 0)
            {
                return;
            }

            if (player != null)
            {
                this.RecheckGround(player.gc);
                this.RecheckGround(player.slopeCheck);
            }

            this.rebuilt.Clear();
        }

        private void RecheckGround(GroundCheckGroup group)
        {
            if (group == null)
            {
                return;
            }

            foreach (GroundCheck check in GroundChecks(group))
            {
                if (check == null || !check.isActiveAndEnabled || !this.rebuilt.Exists(check.cols.Contains))
                {
                    continue;
                }

                bool was = check.touchingGround;
                check.ForceGroundCheck();
                if (was && !check.touchingGround)
                {
                    UkmcPlugin.Log.LogInfo(
                        "ground: the blocks under V1 changed, and it is in the air now"
                        + (check.slopeCheck ? " (slope check)" : string.Empty));
                }
            }
        }

        private void KeepGroundHonest(NewMovement player)
        {
            if (player == null)
            {
                return;
            }

            this.KeepGroundHonest(player, player.gc);
            this.KeepGroundHonest(player, player.slopeCheck);
        }

        private void KeepGroundHonest(NewMovement player, GroundCheckGroup group)
        {
            if (group == null)
            {
                return;
            }

            foreach (GroundCheck check in GroundChecks(group))
            {
                if (check == null || !check.isActiveAndEnabled || !check.touchingGround
                    || check.capsule == null || !check.cols.Exists(this.IsBlocks))
                {
                    continue;
                }

                CapsuleCollider capsule = check.capsule;
                Vector3 up = -player.rb.GetGravityDirection();
                Vector3 centre = capsule.transform.TransformPoint(capsule.center);
                float half = Mathf.Max(0f, capsule.height * 0.5f - capsule.radius);
                int count = Physics.OverlapCapsuleNonAlloc(
                    centre + up * half,
                    centre - up * half,
                    capsule.radius + GroundSlack,
                    this.overlap,
                    1 << EnvironmentLayer,
                    QueryTriggerInteraction.Ignore);
                bool reached = false;
                for (int index = 0; index < count && !reached; index++)
                {
                    reached = this.IsBlocks(this.overlap[index])
                        && check.cols.Contains(this.overlap[index]);
                }

                if (reached)
                {
                    continue;
                }

                check.ForceGroundCheck();
                UkmcPlugin.Log.LogInfo(
                    "ground: V1's " + (check.slopeCheck ? "slope check" : "ground check")
                    + " held blocks it no longer reaches: it looked again, "
                    + (check.touchingGround ? "on the ground" : "in the air"));
            }
        }

        /// <summary>
        /// Lift V1 to the first section top face above when its capsule is
        /// inside one. Upstream scans its block data for the top of the column;
        /// we only have the mesh, so the search starts far above the head: a
        /// ray from just above it can start inside a solid region and only meet
        /// that region's bottom face. Only faces whose normal points up count,
        /// so a cave ceiling is skipped. The puppet follows V1 out, which also
        /// frees the Minecraft player when it was the one buried.
        /// </summary>
        private void LiftOutOfBlocks(NewMovement player)
        {
            if (player == null || !player.enabled || player.rb == null || player.rb.isKinematic
                || player.playerCollider == null)
            {
                return;
            }

            CapsuleCollider capsule = player.playerCollider as CapsuleCollider;
            if (capsule == null)
            {
                return;
            }

            Bounds bounds = capsule.bounds;
            // A capsule wedged with zero clearance does not count as
            // penetrating the shrunken overlap below, but right after pairing
            // the block at its centre being solid is the same burial and lifts
            // the same way. It only counts inside the hold window: the anchor
            // is fixed while V1 plays, so once V1 has moved away its mapped
            // block says nothing about where V1 really is, and trusting it
            // lifted V1 thousands of times.
            bool buried = Time.realtimeSinceStartup < this.holdUntil
                && this.world.SolidAtPosition(this.anchor, bounds.center.x, bounds.center.y, bounds.center.z);
            float surface = float.MaxValue;
            bool found = false;
            if (buried)
            {
                found = this.world.TrySurfaceAbove(
                    this.anchor, bounds.center.x, bounds.center.y, bounds.center.z, 16f, out surface);
            }

            bool penetrating = false;
            if (!found)
            {
                if (!buried)
                {
                    penetrating = this.CapsulePenetrates(capsule);
                    if (!penetrating)
                    {
                        ClipEntry free = this.clip.Note(false, Time.realtimeSinceStartup);
                        if (free.ClearedAfter >= 10)
                        {
                            UkmcPlugin.Log.LogInfo(
                                "ground: V1 stopped clipping after " + free.ClearedAfter
                                + " frames at " + this.MinecraftPosition(this.lastClipCenter));
                        }

                        return;
                    }
                }

                Vector3 from = new Vector3(bounds.center.x, bounds.max.y + 64f, bounds.center.z);
                int count = Physics.RaycastNonAlloc(
                    from,
                    Vector3.down,
                    this.hitBuffer,
                    64f + bounds.size.y + 2f,
                    ~0,
                    QueryTriggerInteraction.Ignore);
                float closest = float.MaxValue;
                for (int index = 0; index < count; index++)
                {
                    RaycastHit hit = this.hitBuffer[index];
                    // The nearest exit upward is the lowest top face above the
                    // feet, not the highest: a body can be buried under several
                    // solid layers.
                    if (this.IsBlocks(hit.collider)
                        && hit.normal.y > 0.5f
                        && hit.point.y > bounds.min.y + 0.05f
                        && hit.point.y < surface)
                    {
                        surface = hit.point.y;
                        closest = hit.distance;
                    }
                }

                found = closest != float.MaxValue;
            }

            float raise = surface - bounds.min.y + 0.02f;
            if (penetrating)
            {
                // The grace frame and its line come from one state machine, so
                // the logged frame is always the deciding one.
                this.lastClipCenter = bounds.center;
                bool centerInside = this.CapsuleCenterInside(capsule);
                ClipEntry entry = this.clip.Note(true, Time.realtimeSinceStartup);
                if (entry.LogFirst)
                {
                    UkmcPlugin.Log.LogInfo(
                        "ground: V1 clipped into a section at " + this.MinecraftPosition(bounds.center)
                        + ", center inside " + centerInside
                        + ", would lift " + raise.ToString("0.00")
                        + (entry.Suppressed > 0 ? " (" + entry.Suppressed + " recent clip(s) not shown)" : string.Empty)
                        + ", one grace frame");
                }
                else if (entry.LogAgain)
                {
                    UkmcPlugin.Log.LogInfo(
                        "ground: V1 still clipped at " + this.MinecraftPosition(bounds.center)
                        + ", center inside " + centerInside
                        + " after " + entry.Streak
                        + " frames, would lift " + raise.ToString("0.00"));
                }

                if (entry.Grace)
                {
                    return;
                }

                // A side graze is ULTRAKILL's own collision to resolve; only a
                // body whose center is inside the section is really buried.
                if (!centerInside)
                {
                    return;
                }
            }
            liftProbe++;
            if (liftProbe % 120 == 0)
            {
                UkmcPlugin.Log.LogInfo(
                    "ground: lift probe buried " + buried
                    + " found " + found
                    + " surface " + (found ? surface.ToString("0.00") : "none")
                    + " raise " + raise.ToString("0.00"));
            }

            if (!found || raise <= 0.05f)
            {
                return;
            }

            // A side wall can present a top face far above; refusing the big
            // raise is what stops a clip from climbing the wall frame by frame.
            float maxRaise = buried ? 16f : 4f;
            if (raise > maxRaise)
            {
                if (Time.realtimeSinceStartup >= this.nextLiftTime)
                {
                    this.nextLiftTime = Time.realtimeSinceStartup + LiftCooldown;
                    UkmcPlugin.Log.LogInfo(
                        "ground: refused a lift of " + raise.ToString("0.00")
                        + " at " + this.MinecraftPosition(bounds.center)
                        + ", over the " + maxRaise.ToString("0.0") + " cap");
                }

                return;
            }

            if (Time.realtimeSinceStartup < this.nextLiftTime)
            {
                return;
            }

            this.nextLiftTime = Time.realtimeSinceStartup + LiftCooldown;

            Vector3 position = player.transform.position + Vector3.up * raise;
            player.transform.position = position;
            player.rb.position = position;
            Vector3 velocity = player.rb.velocity;
            if (velocity.y < 0f)
            {
                player.rb.velocity = new Vector3(velocity.x, 0f, velocity.z);
            }

            ForceGroundChecks(player);
            UkmcPlugin.Log.LogInfo(
                "ground: lifted V1 out of a section at " + this.MinecraftPosition(position)
                + " by " + raise.ToString("0.00"));
        }

        /// <summary>
        /// V1's position in Minecraft's block coordinates for the clip log,
        /// through the same mapping the pose and combat paths use.
        /// </summary>
        private string MinecraftPosition(Vector3 position)
        {
            Vector3? mapped = this.MapToMinecraft(position);
            if (!mapped.HasValue)
            {
                return "unmapped";
            }

            return "[" + mapped.Value.x.ToString("0.00")
                + "," + mapped.Value.y.ToString("0.00")
                + "," + mapped.Value.z.ToString("0.00") + "]";
        }

        /// <summary>
        /// Flag a movement the world cannot explain: more than
        /// <see cref="MoveWatch.MaxDistance"/> blocks inside one second. A clip
        /// that resolves the wrong way shows here with the positions that
        /// decided it.
        /// </summary>
        private void WatchMove(NewMovement v1)
        {
            if (v1 == null || v1.transform == null)
            {
                this.move.Reset();
                return;
            }

            Vector3 position = v1.transform.position;
            MoveReport report = this.move.Note(position.x, position.y, position.z, Time.realtimeSinceStartup);
            if (!report.Excessive)
            {
                return;
            }

            UkmcPlugin.Log.LogWarning(
                "ground: V1 moved " + report.Distance.ToString("0.0")
                + " blocks in " + report.Seconds.ToString("0.00") + " s from "
                + this.MinecraftPosition(new Vector3(report.FromX, report.FromY, report.FromZ))
                + " to " + this.MinecraftPosition(new Vector3(report.ToX, report.ToY, report.ToZ))
                + ", velocity " + (v1.rb != null ? v1.rb.velocity.ToString() : "no rb"));
        }

        /// <summary>
        /// The capsule overlaps one of our section colliders. The radius is
        /// shrunk so resting contact on a surface does not count, only real
        /// penetration.
        /// </summary>
        private bool CapsulePenetrates(CapsuleCollider capsule)
        {
            Bounds bounds = capsule.bounds;
            float half = Mathf.Max(0f, capsule.height * 0.5f - capsule.radius);
            Vector3 p1 = new Vector3(bounds.center.x, bounds.center.y - half, bounds.center.z);
            Vector3 p2 = new Vector3(bounds.center.x, bounds.center.y + half, bounds.center.z);
            int count = Physics.OverlapCapsuleNonAlloc(
                p1,
                p2,
                Mathf.Max(0.01f, capsule.radius - 0.05f),
                this.overlap,
                ~0,
                QueryTriggerInteraction.Ignore);
            for (int index = 0; index < count; index++)
            {
                if (this.IsBlocks(this.overlap[index]))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The capsule's centre sits inside one of our section colliders: the
        /// difference between a wall graze and a body really buried.
        /// </summary>
        private bool CapsuleCenterInside(CapsuleCollider capsule)
        {
            Bounds bounds = capsule.bounds;
            int count = Physics.OverlapBoxNonAlloc(
                bounds.center,
                Vector3.one * 0.05f,
                this.overlap,
                Quaternion.identity,
                ~0,
                QueryTriggerInteraction.Ignore);
            for (int index = 0; index < count; index++)
            {
                if (this.IsBlocks(this.overlap[index]))
                {
                    return true;
                }
            }

            return false;
        }

        public static void ForceGroundChecks(NewMovement player)
        {
            if (player == null)
            {
                return;
            }

            foreach (GroundCheckGroup group in new[] { player.gc, player.slopeCheck })
            {
                if (group == null)
                {
                    continue;
                }

                foreach (GroundCheck check in GroundChecks(group))
                {
                    if (check != null && check.isActiveAndEnabled)
                    {
                        check.ForceGroundCheck();
                    }
                }
            }
        }

        private bool IsBlocks(Collider collider)
        {
            return collider != null && collider.GetComponent<UkmcSection>() != null;
        }

        private bool IsOwnCollider(Collider collider)
        {
            NewMovement v1 = MonoSingleton<NewMovement>.Instance;
            return v1 != null
                && (collider == v1.playerCollider
                    || collider.transform == v1.transform
                    || collider.transform.IsChildOf(v1.transform));
        }

        private float V1FeetY(NewMovement v1)
        {
            // The sandbox and menus can lack the collider; the transform
            // height is then the best feet estimate, as in the snapshot.
            return v1.playerCollider != null
                ? v1.playerCollider.bounds.min.y
                : v1.transform.position.y;
        }

        /// <summary>
        /// A level loaded: the section GameObjects and their meshes belong to
        /// the old scene, and the anchor pairs a V1 that no longer exists.
        /// </summary>
        public void OnSceneLoaded()
        {
            foreach (SectionObject entry in this.objects.Values)
            {
                if (entry.Mesh != null)
                {
                    UnityEngine.Object.Destroy(entry.Mesh);
                }
            }

            this.objects.Clear();
            this.rebuilt.Clear();
            this.emptyMeshes.Clear();
            this.anchor.Clear();
            this.held = false;
            this.holdDone = false;
            this.placed = 0;
            // The scene unload destroyed every section GameObject, but the
            // link's block cache still holds the data. Re-queue all cached
            // sections so none are permanently lost in the new scene.
            this.world.MarkAllPending();
        }

        /// <summary>Main-thread work: apply removals, then mesh within budget.</summary>
        public void Drain(bool v1Mode)
        {
            uint id = this.world.WorldId;
            if (id != this.shownWorld)
            {
                this.shownWorld = id;
                this.Clear();
                this.anchor.Clear();
                this.placed = 0;
                if (id != 0)
                {
                    UkmcPlugin.Log.LogInfo("block world " + id + ": streaming sections");
                }
            }

            foreach (SectionKey key in this.world.TakeRemoved())
            {
                this.Destroy(key, "unloaded");
            }

            if (!v1Mode)
            {
                // Keep Minecraft colliders off in Steve mode so ULTRAKILL's
                // own level and elevator intro run unobstructed.
                this.ReleaseHold(MonoSingleton<NewMovement>.Instance);
                this.SetSectionsActive(false);
                return;
            }

            this.SetSectionsActive(true);

            if (!this.anchor.IsSet || this.reanchor)
            {
                this.reanchor = false;
                this.ReleaseHold(MonoSingleton<NewMovement>.Instance);
                this.anchor.Clear();
                this.holdDone = false;
                this.TryAnchor();
                if (this.anchor.IsSet)
                {
                    this.RepositionAll();
                    this.world.MarkMissingPending(this.objects.Keys);
                }
            }

            if (this.anchor.IsSet)
            {
                var watch = Stopwatch.StartNew();
                float budget = this.held ? FrameBudgetMs : 2f;
                int maxSections = this.held ? 16 : 2;
                SectionKey section;
                SectionMesh mesh;
                int applied = 0;
                while (applied < maxSections
                    && watch.Elapsed.TotalMilliseconds < budget
                    && this.world.TryTakeNearest(out section, out mesh))
                {
                    this.Apply(section, mesh);
                    this.placed++;
                    applied++;
                }

                // Only force an immediate full-scene SyncTransforms while held
                // waiting for the ground section; normal streaming lets Unity
                // sync once per FixedUpdate without stalling the main thread.
                if (applied > 0 && this.held)
                {
                    Physics.SyncTransforms();
                }
            }

            if (UkmcPlugin.DevDiagnosticsOn && Time.realtimeSinceStartup >= this.nextReport)
            {
                this.nextReport = Time.realtimeSinceStartup + 5f;
                string own = "no player";
                if (this.world.PlayerPos != null)
                {
                    var key = new SectionKey(
                        (int)Math.Floor(this.world.PlayerPos[0]) >> 4,
                        ((int)Math.Floor(this.world.PlayerPos[1]) - 1) >> 4,
                        (int)Math.Floor(this.world.PlayerPos[2]) >> 4);
                    SectionObject entry = null;
                    this.objects.TryGetValue(key, out entry);
                    own = entry != null && entry.Go != null
                        ? "placed " + key + " at " + entry.Go.transform.position.ToString("0.0")
                        : "missing " + key;
                }

                NewMovement now = MonoSingleton<NewMovement>.Instance;
                UkmcPlugin.Log.LogInfo(
                    "block world " + id + ": " + this.placed + " sections placed, "
                    + this.objects.Count + " live, anchor "
                    + (this.anchor.IsSet ? "set" : "unset")
                    + ", own section " + own
                    + ", v1 feet " + (now != null && now.playerCollider != null
                        ? now.playerCollider.bounds.min.y.ToString("0.00")
                        : "none")
                    + ", anchor v1 y " + this.pairV1Y.ToString("0.0")
                    + " mc y " + this.pairMcY.ToString("0.0")
                    + ", player " + (this.world.PlayerPos != null ? "pos" : "none")
                    + ", v1 " + (MonoSingleton<NewMovement>.Instance != null ? "ok" : "none")
                    + ", palette " + this.world.PaletteCount
                    + ", nonair " + this.world.NonAirCells
                    + ", timeScale " + Time.timeScale
                    + ", scene " + SceneHelper.CurrentScene);
            }
        }

        /// <summary>
        /// Pair the latest wire player position with V1's Unity feet. Skipped
        /// in menus, where the pose is not the one the player will drive.
        /// </summary>
        private void TryAnchor()
        {
            double[] player = this.world.PlayerPos;
            NewMovement v1 = MonoSingleton<NewMovement>.Instance;
            if (player == null || player.Length < 3 || v1 == null)
            {
                this.LogAnchorWait("player " + (player == null ? "none" : "pos") + ", v1 " + (v1 == null ? "none" : "ok"));
                return;
            }

            string scene = SceneHelper.CurrentScene;
            if (Time.timeScale <= 0f
                || string.IsNullOrEmpty(scene)
                || scene.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                this.LogAnchorWait("timeScale " + Time.timeScale + ", scene " + scene);
                return;
            }

            // Wait for ULTRAKILL's level intro / elevator drop to finish so
            // Minecraft's floor never catches V1 mid-drop before movement is
            // activated.
            if (!v1.activated)
            {
                this.LogAnchorWait("player not activated yet in " + scene);
                return;
            }

            Transform t = v1.transform;
            int px = (int)Math.Floor(player[0]);
            int py = (int)Math.Floor(player[1]);
            int pz = (int)Math.Floor(player[2]);
            if (this.world.Mark(px, py, pz) == '?' || this.world.Mark(px, py - 1, pz) == '?')
            {
                this.LogAnchorWait("blocks around the player are still streaming");
                return;
            }

            float feetY = this.V1FeetY(v1);
            this.anchor.Set(
                this.world.WorldId,
                player,
                new[] { t.position.x, feetY, t.position.z });
            // The hold below only bridges the first seconds after pairing,
            // while the section under V1 is still being meshed.
            this.holdUntil = Time.realtimeSinceStartup + 5f;
            this.pairV1Y = feetY;
            this.pairMcY = (float)player[1];
            if (Time.realtimeSinceStartup >= this.nextAnchorLog)
            {
                this.nextAnchorLog = Time.realtimeSinceStartup + 5f;
                UkmcPlugin.Log.LogInfo(
                    "anchor set: v1 y " + feetY.ToString("0.0")
                    + ", mc y " + player[1].ToString("0.0"));
            }
        }

        private void LogAnchorWait(string detail)
        {
            if (Time.realtimeSinceStartup < this.nextAnchorLog)
            {
                return;
            }

            this.nextAnchorLog = Time.realtimeSinceStartup + 5f;
            UkmcPlugin.Log.LogInfo("anchor waiting: " + detail);
        }

        private void Apply(SectionKey key, SectionMesh mesh)
        {
            if (mesh == null || mesh.TriangleCount == 0)
            {
                this.emptyMeshes.Add(key);
                if (this.emptyMeshes.Count > 512)
                {
                    this.emptyMeshes.Clear();
                }

                if (this.world.PlayerPos != null
                    && key.Equals(new SectionKey(
                        (int)Math.Floor(this.world.PlayerPos[0]) >> 4,
                        ((int)Math.Floor(this.world.PlayerPos[1]) - 1) >> 4,
                        (int)Math.Floor(this.world.PlayerPos[2]) >> 4)))
                {
                    UkmcPlugin.Log.LogInfo(
                        "block world: the player's ground section " + key + " meshed empty");
                }

                this.Destroy(key, "empty mesh");
                return;
            }

            SectionObject entry;
            if (!this.objects.TryGetValue(key, out entry))
            {
                var go = new GameObject("ukmc-section " + key);
                go.layer = EnvironmentLayer;
                go.AddComponent<UkmcSection>();
                MeshCollider collider = go.AddComponent<MeshCollider>();                collider.convex = false;
                // Upstream's cooking flags: fast midphase and cleaned, welded
                // vertices make the collider cook and collide better.
                collider.cookingOptions = MeshColliderCookingOptions.CookForFasterSimulation
                    | MeshColliderCookingOptions.EnableMeshCleaning
                    | MeshColliderCookingOptions.WeldColocatedVertices
                    | MeshColliderCookingOptions.UseFastMidphase;
                var unity = new Mesh { name = go.name };
                MeshFilter filter = go.AddComponent<MeshFilter>();
                filter.sharedMesh = unity;
                MeshRenderer renderer = go.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = DepthOnly.Material();
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                renderer.enabled = false;
                entry = new SectionObject(go, collider, unity, renderer);
                this.objects.Add(key, entry);
            }

            float x, y, z;
            this.anchor.Map(
                key.X * SectionMesher.Side,
                key.Y * SectionMesher.Side,
                key.Z * SectionMesher.Side,
                out x, out y, out z);
            entry.Go.transform.position = new Vector3(x, y, z);

            entry.Mesh.Clear();
            var vertices = new Vector3[mesh.Vertices.Count / 3];
            for (int i = 0; i < vertices.Length; i++)
            {
                // Minecraft x grows opposite to Unity x, so each section is
                // mirrored around its own origin.
                vertices[i] = new Vector3(
                    -mesh.Vertices[i * 3] * BlockAnchor.UnitsPerBlock,
                    mesh.Vertices[i * 3 + 1] * BlockAnchor.UnitsPerBlock,
                    mesh.Vertices[i * 3 + 2] * BlockAnchor.UnitsPerBlock);
            }

            // BlockMesher emits clockwise triangles in right-handed space;
            // mirroring X into Unity's left-handed space makes those exact
            // indices wind clockwise seen from outside (outward front faces).
            var triangles = mesh.Triangles.ToArray();

            entry.Mesh.vertices = vertices;
            entry.Mesh.triangles = triangles;
            entry.Mesh.RecalculateBounds();

            // Unity does not recook a collider when the mesh instance is the
            // same, so clear it first to force the update.
            entry.Collider.sharedMesh = null;
            entry.Collider.sharedMesh = entry.Mesh;
            this.rebuilt.Add(entry.Collider);
        }

        private void Destroy(SectionKey key, string reason)
        {
            SectionObject entry;
            if (this.objects.TryGetValue(key, out entry))
            {
                if (this.world.PlayerPos != null
                    && key.Equals(new SectionKey(
                        (int)Math.Floor(this.world.PlayerPos[0]) >> 4,
                        ((int)Math.Floor(this.world.PlayerPos[1]) - 1) >> 4,
                        (int)Math.Floor(this.world.PlayerPos[2]) >> 4)))
                {
                    UkmcPlugin.Log.LogInfo(
                        "block world: destroyed the player's ground section " + key + " (" + reason + ")");
                }

                UnityEngine.Object.Destroy(entry.Go);
                UnityEngine.Object.Destroy(entry.Mesh);
                this.objects.Remove(key);
            }
        }

        /// <summary>
        /// Draw the streamed Minecraft sections as depth-only occluders while
        /// the V1 picture is captured, and stop after. Main thread only.
        /// </summary>
        internal void SetOccluders(bool on)
        {
            foreach (SectionObject entry in this.objects.Values)
            {
                if (entry.Renderer != null)
                {
                    entry.Renderer.enabled = on;
                }
            }
        }

        private bool sectionsActive = true;

        private void SetSectionsActive(bool active)
        {
            if (this.sectionsActive == active)
            {
                return;
            }

            this.sectionsActive = active;
            foreach (SectionObject entry in this.objects.Values)
            {
                if (entry.Go != null)
                {
                    entry.Go.SetActive(active);
                }
            }

            Physics.SyncTransforms();
        }

        private void RepositionAll()
        {
            if (!this.anchor.IsSet || this.objects.Count == 0)
            {
                return;
            }

            foreach (KeyValuePair<SectionKey, SectionObject> pair in this.objects)
            {
                if (pair.Value.Go == null)
                {
                    continue;
                }

                float x, y, z;
                this.anchor.Map(
                    pair.Key.X * SectionMesher.Side,
                    pair.Key.Y * SectionMesher.Side,
                    pair.Key.Z * SectionMesher.Side,
                    out x, out y, out z);
                pair.Value.Go.transform.position = new Vector3(x, y, z);
            }

            Physics.SyncTransforms();
        }

        private void Clear()
        {
            var keys = new List<SectionKey>(this.objects.Keys);
            foreach (SectionKey key in keys)
            {
                this.Destroy(key, "world cleared");
            }
        }

        private sealed class SectionObject
        {
            public SectionObject(GameObject go, MeshCollider collider, Mesh mesh, Renderer renderer)
            {
                this.Go = go;
                this.Collider = collider;
                this.Mesh = mesh;
                this.Renderer = renderer;
            }

            public GameObject Go { get; }

            public MeshCollider Collider { get; }

            public Mesh Mesh { get; }

            /// <summary>Depth-only occluder used by the V1 picture capture.</summary>
            public Renderer Renderer { get; }
        }
    }
}
