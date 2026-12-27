#if ABPLAYER_PICO
using UnityEngine;
using UnityEngine.UI;

// Shared discrete-target magnetic snap for gaze rays.
// Never feeds the snapped pose back into the raw filter so leaving a target
// for its neighbour remains immediate and predictable.
internal struct PicoTargetSnap
{
    Selectable hovered;
    float outsideTime;

    public Selectable Hovered => hovered;
    public bool Active => hovered && hovered.isActiveAndEnabled && hovered.IsInteractable() &&
                          hovered.transform is RectTransform;

    public void Reset()
    {
        hovered = null;
        outsideTime = -1f;
    }

    public void CopyFrom(in PicoTargetSnap other)
    {
        hovered = other.hovered;
        outsideTime = other.outsideTime;
    }

    public void Hover(Selectable control)
    {
        // Continuous controls (seek, scroll, text, WebView) need the exact hit.
        hovered = control is Button or Toggle ? control : null;
        outsideTime = -1f;
    }

    public Vector3 Apply(Vector3 origin, Vector3 direction, float dt,
        float maxMissDeg, float holdSeconds, float insetDeg)
    {
        if (!Active) return direction;
        var target = (RectTransform)hovered.transform;
        var plane = new Plane(target.forward, target.position);
        var ray = new Ray(origin, direction);
        if (!plane.Raycast(ray, out float distance) || distance <= .05f) return direction;
        Vector2 point = target.InverseTransformPoint(ray.GetPoint(distance));
        var rect = target.rect;
        var hitRect = rect;
        if (hovered.targetGraphic && hovered.targetGraphic.transform == target)
        {
            var pad = hovered.targetGraphic.raycastPadding;
            var expanded = Rect.MinMaxRect(rect.xMin + pad.x, rect.yMin + pad.y, rect.xMax - pad.z, rect.yMax - pad.w);
            if (expanded.width > 0f && expanded.height > 0f) hitRect = expanded;
        }
        Vector2 edge = new(Mathf.Clamp(point.x, hitRect.xMin, hitRect.xMax), Mathf.Clamp(point.y, hitRect.yMin, hitRect.yMax));
        float miss = Vector3.Angle(direction, target.TransformPoint(edge) - origin);
        // Small excursions across the edge should not change a click. A sustained
        // or unambiguous move must release even at a shared edge.
        // dt precedes the current observation. A single late frame cannot
        // constitute sustained evidence that the user crossed the boundary.
        outsideTime = hitRect.Contains(point) ? -1f : outsideTime < 0f ? 0f : outsideTime + dt;
        if (miss > maxMissDeg || outsideTime > holdSeconds) return direction;
        // Center compact axes, inset the hit on long ones. Do not pull a
        // pointer to the middle of a wide poster or full-screen button.
        float radius = distance * Mathf.Tan(insetDeg * Mathf.Deg2Rad);
        float Axis(float value, float center, float size, float scale)
        {
            float extent = Mathf.Max(0f, size * .5f - radius / Mathf.Max(.00001f, Mathf.Abs(scale)));
            return Mathf.Clamp(value, center - extent, center + extent);
        }
        Vector3 scale = target.lossyScale;
        Vector2 anchor = new(Axis(point.x, rect.center.x, rect.width, scale.x),
                             Axis(point.y, rect.center.y, rect.height, scale.y));
        return (target.TransformPoint(anchor) - origin).normalized;
    }
}

// Filter the world direction, not eye rotation relative to a moving head.
// Never feed the snapped position back into the filter: the user must be
// able to leave a target by looking at its neighbour.
internal sealed class PicoGazeAim
{
    Vector3 direction;
    Vector3 pendingRaw;
    bool jumpPending;
    PicoTargetSnap snap;

    public bool HasDirection => direction != Vector3.zero;

    public void Reset()
    {
        direction = default;
        pendingRaw = default;
        jumpPending = false;
        snap.Reset();
    }

    public void CopyFrom(PicoGazeAim other)
    {
        if (other == null) return;
        direction = other.direction;
        pendingRaw = other.pendingRaw;
        jumpPending = other.jumpPending;
        snap.CopyFrom(other.snap);
    }

    public void Hover(Selectable control) => snap.Hover(control);

    public Quaternion Sample(Vector3 origin, Quaternion gaze, float dt, float pinchTension = 0f)
    {
        Vector3 raw = gaze * Vector3.forward;
        if (direction == Vector3.zero || dt > .1f)
        {
            direction = raw;
            jumpPending = false;
        }
        else
        {
            float angle = Vector3.Angle(direction, raw);
            // Reject a single outlier or chaotic blink spike, then follow a real
            // saccade without sweeping the pointer through intermediate controls.
            if (angle >= 2f)
            {
                if (jumpPending && Vector3.Angle(pendingRaw, raw) < 2.5f)
                {
                    direction = raw;
                    jumpPending = false;
                }
                else
                {
                    pendingRaw = raw;
                    jumpPending = true;
                }
            }
            else
            {
                jumpPending = false;
                if (angle > .09f)
                {
                    float tau = Mathf.Lerp(.055f, .010f, Mathf.InverseLerp(.45f, 1.65f, angle));
                    if (pinchTension > 0f && angle < .9f)
                        tau = Mathf.Lerp(tau, .075f, pinchTension * .5f);
                    direction = Vector3.Lerp(direction, raw, 1f - Mathf.Exp(-dt / tau)).normalized;
                }
            }
        }
        float maxMiss = Mathf.Lerp(.28f, .36f, pinchTension);
        float holdSec = Mathf.Lerp(.055f, .095f, pinchTension);
        var aim = snap.Apply(origin, direction, dt, maxMiss, holdSec, .85f);
        return Quaternion.FromToRotation(raw, aim) * gaze;
    }

    public Quaternion Hold(Vector3 origin, Quaternion fallbackGaze, float dt, float pinchTension = 0f)
    {
        if (direction == Vector3.zero) return fallbackGaze;
        Vector3 raw = fallbackGaze * Vector3.forward;
        float maxMiss = Mathf.Lerp(.28f, .36f, pinchTension);
        float holdSec = Mathf.Lerp(.055f, .095f, pinchTension);
        var aim = snap.Apply(origin, direction, dt, maxMiss, holdSec, .85f);
        return Quaternion.FromToRotation(raw, aim) * fallbackGaze;
    }

#if UNITY_EDITOR
    internal static void Check()
    {
        var aim = new PicoGazeAim();
        foreach (float hz in new[] { 72f, 90f, 120f })
        {
            aim.Reset();
            float Step(float yaw) => Vector3.Angle(Vector3.forward,
                aim.Sample(Vector3.zero, Quaternion.Euler(0, yaw, 0), 1f / hz) * Vector3.forward);
            Step(0);
            for (int i = 0; i < 60; i++)
                if (Step(i % 2 == 0 ? .42f : -.42f) > .14f)
                    throw new System.InvalidOperationException("Gaze jitter was not damped.");
            if (Step(8) > .14f || Step(0) > .14f || Step(-8) > .14f || Step(-8) < 7.95f)
                throw new System.InvalidOperationException("Gaze outlier or saccade response failed.");
            // Chaotic opposite-direction spikes must not be accepted as a confirmed saccade.
            aim.Reset();
            Step(0);
            if (Step(10) > .14f || Step(-10) > .14f)
                throw new System.InvalidOperationException("Chaotic blink spike escaped gaze filter.");
            aim.Reset();
            if (Step(20) < 19.95f) throw new System.InvalidOperationException("Stale gaze after focus loss.");
        }
        var button = new GameObject("Gaze edge", typeof(RectTransform), typeof(Button));
        var slider = new GameObject("Gaze precision", typeof(RectTransform), typeof(Slider));
        try
        {
            foreach (var node in new[] { button, slider })
            {
                var rect = (RectTransform)node.transform;
                rect.position = Vector3.forward;
                rect.sizeDelta = Vector2.one * .025f;
            }
            aim.Reset();
            aim.Hover(button.GetComponent<Button>());
            float Look(float yaw, float dt) => Vector3.Angle(Vector3.forward,
                aim.Sample(Vector3.zero, Quaternion.Euler(0, yaw, 0), dt) * Vector3.forward);
            if (Look(.85f, .12f) > .05f || Look(.85f, .035f) > .05f || Look(.85f, .035f) < .8f)
                throw new System.InvalidOperationException("Gaze edge hysteresis failed.");
            aim.Reset();
            aim.Hover(slider.GetComponent<Slider>());
            if (Look(.5f, .01f) < .48f) throw new System.InvalidOperationException("Gaze snapped a slider.");
            PicoHandAim.Check(button.GetComponent<Button>(), slider.GetComponent<Slider>());
        }
        finally
        {
            Object.DestroyImmediate(button);
            Object.DestroyImmediate(slider);
        }
    }
#endif
}

// Lightweight optical jitter damping and single-frame glitch rejection for OpenXR hand rays.
// Hand rays intentionally stay 1:1 direct with no magnetic button snap so pointing feels immediate.
internal sealed class PicoHandAim
{
    Pose filtered;
    Pose pendingPose;
    Vector3 prevDir;
    Vector3 filteredDirVel;
    bool initialized;
    bool jumpPending;

    public float LastFilterAngle { get; private set; }

    public void Reset()
    {
        filtered = Pose.identity;
        pendingPose = Pose.identity;
        prevDir = default;
        filteredDirVel = Vector3.zero;
        initialized = false;
        jumpPending = false;
        LastFilterAngle = 0f;
    }

    public Pose Sample(Pose raw, float dt, bool pressed, bool dragging, float pinchTension = 0f)
    {
        Vector3 rawDir = raw.rotation * Vector3.forward;
        if (!initialized || dt > .1f)
        {
            filtered = raw;
            prevDir = rawDir;
            filteredDirVel = Vector3.zero;
            initialized = true;
            jumpPending = false;
        }
        else
        {
            float angle = Quaternion.Angle(filtered.rotation, raw.rotation);
            float posDelta = Vector3.Distance(filtered.position, raw.position);
            // Reject a single-frame optical skeleton glitch when not actively dragging.
            if (!dragging && (angle > 10f || posDelta > .12f))
            {
                if (jumpPending &&
                    Quaternion.Angle(pendingPose.rotation, raw.rotation) < 6f &&
                    Vector3.Distance(pendingPose.position, raw.position) < .08f)
                {
                    filtered = raw;
                    prevDir = rawDir;
                    filteredDirVel = Vector3.zero;
                    jumpPending = false;
                }
                else
                {
                    pendingPose = raw;
                    jumpPending = true;
                }
            }
            else
            {
                jumpPending = false;
                // True One-Euro style signed velocity filter: alternating jitter cancels
                // out near zero while sustained directional sweeps pass straight through.
                float safeDt = Mathf.Max(dt, .004f);
                Vector3 rawDirVel = (rawDir - prevDir) / safeDt;
                prevDir = rawDir;
                float velBlend = 1f - Mathf.Exp(-safeDt / .045f);
                filteredDirVel = Vector3.Lerp(filteredDirVel, rawDirVel, velBlend);
                float smoothDegPerSec = filteredDirVel.magnitude * Mathf.Rad2Deg;

                if (!pressed && angle <= .06f && posDelta <= .0004f)
                {
                    // Stationary hover micro-deadzone eliminates optical buzz.
                }
                else
                {
                    float tau;
                    if (pressed)
                    {
                        // Keep drag initiation responsive (0.012s) and active drags 1:1 (0.005s).
                        tau = dragging ? .005f : .012f;
                    }
                    else
                    {
                        float motion = Mathf.Max(
                            Mathf.InverseLerp(.30f, 1.20f, angle),
                            Mathf.InverseLerp(6f, 24f, smoothDegPerSec),
                            Mathf.InverseLerp(.004f, .020f, posDelta));
                        tau = Mathf.Lerp(.032f, .004f, motion);
                        // Light pre-pinch stabilization counters involuntary wrist dip without feeling sticky.
                        if (pinchTension > 0f && angle < 1.5f && posDelta < .012f)
                            tau = Mathf.Lerp(tau, .065f, pinchTension * .75f);
                    }
                    float blend = 1f - Mathf.Exp(-dt / tau);
                    filtered.position = Vector3.Lerp(filtered.position, raw.position, blend);
                    filtered.rotation = Quaternion.Slerp(filtered.rotation, raw.rotation, blend);
                }
            }
        }
        LastFilterAngle = Quaternion.Angle(raw.rotation, filtered.rotation);
        return filtered;
    }

#if UNITY_EDITOR
    internal static void Check(Button button, Slider slider)
    {
        var hand = new PicoHandAim();
        foreach (float hz in new[] { 72f, 90f, 120f })
        {
            hand.Reset();
            float dt = 1f / hz;
            hand.Sample(Pose.identity, dt, false, false);
            for (int i = 0; i < 60; i++)
            {
                var p = hand.Sample(new Pose(Vector3.zero, Quaternion.Euler(0, i % 2 == 0 ? .35f : -.35f, 0)), dt, false, false);
                if (Quaternion.Angle(Quaternion.identity, p.rotation) > .16f)
                    throw new System.InvalidOperationException("Hand hover jitter was not damped.");
            }
            // Single-frame optical glitch must be rejected while sustained motion follows.
            var glitch = hand.Sample(new Pose(Vector3.zero, Quaternion.Euler(0, 18f, 0)), dt, false, false);
            if (Quaternion.Angle(Quaternion.identity, glitch.rotation) > .5f)
                throw new System.InvalidOperationException("Hand ray accepted a single-frame optical glitch.");
            // Pre-pinch stabilization must resist wrist dip before click.
            hand.Reset();
            hand.Sample(Pose.identity, dt, false, false);
            var dipped = hand.Sample(new Pose(Vector3.zero, Quaternion.Euler(1.1f, 0, 0)), dt, false, false, pinchTension: 1f);
            var free = new PicoHandAim();
            free.Sample(Pose.identity, dt, false, false);
            var moved = free.Sample(new Pose(Vector3.zero, Quaternion.Euler(1.1f, 0, 0)), dt, false, false, pinchTension: 0f);
            if (Quaternion.Angle(Quaternion.identity, dipped.rotation) >= Quaternion.Angle(Quaternion.identity, moved.rotation) * .6f)
                throw new System.InvalidOperationException("Hand pre-pinch stabilization did not damp wrist dip.");
        }
        // Hand ray must stay direct and never snap/stick to button center.
        hand.Reset();
        hand.Sample(Pose.identity, .011f, false, false);
        float movedYaw = Vector3.Angle(Vector3.forward,
            hand.Sample(new Pose(Vector3.zero, Quaternion.Euler(0, 1.05f, 0)), .05f, false, false).rotation * Vector3.forward);
        if (movedYaw < .95f)
            throw new System.InvalidOperationException("Hand ray was sluggish or snapped away from direct aim.");
    }
#endif
}
#endif
