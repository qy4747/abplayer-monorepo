using System.Collections.Generic;
using UnityEngine;
#if !ABPLAYER_PICO
using Meta.XR.MRUtilityKit;
using Labels = Meta.XR.MRUtilityKit.MRUKAnchor.SceneLabels;
#endif

namespace ABPlayer
{
    internal enum WindowBoxKind : byte
    {
        Solid = 0,
        Table = 1,
        Seating = 2,
        Panel = 3
    }

    internal readonly struct WindowBox
    {
        public readonly Vector3 center;
        public readonly Quaternion axes;
        public readonly Vector3 size;
        public readonly WindowBoxKind kind;

        public WindowBox(Vector3 center, Quaternion axes, Vector3 size, WindowBoxKind kind = WindowBoxKind.Solid)
        {
            this.center = center;
            this.axes = axes;
            this.size = size;
            this.kind = kind;
        }
    }

    // Translate the active headset's room data into provider-independent geometry.
    sealed class QuestWindowRoom
    {
        MrukRoomRelight provider;
#if ABPLAYER_PICO
        Transform room;
#else
        MRUKRoom room;
#endif
        int signature;
        bool first = true;
        public bool Pending => provider && provider.WindowRequestPending;
        public void Request()
        {
            provider = Relighted.Instance ? Relighted.Instance.RoomProvider : null;
            if (provider) provider.RequestWindowRoom();
        }

        public bool Changed()
        {
            var next = provider ? provider.WindowRoom : null;
#if ABPLAYER_PICO
            // The provider replaces the tracking root on a new scan. During a scan
            // immutable planes can also arrive in batches under the same root.
            int hash = provider ? System.HashCode.Combine(provider.WindowPlanes.Count,
                provider.WindowBoxes.Count, provider.WindowDoors.Count) : 0;
#else
            int hash = 17;
            if (next && next.Anchors != null)
                foreach (var a in next.Anchors)
                {
                    if (!a) continue;
                    unchecked
                    {
                        hash = hash*31 + a.GetInstanceID();
                        hash = hash*31 + a.transform.localPosition.GetHashCode();
                        hash = hash*31 + a.transform.localRotation.GetHashCode();
                        hash = hash*31 + a.PlaneRect.GetHashCode();
                        hash = hash*31 + a.VolumeBounds.GetHashCode();
                    }
                }
#endif
            if (!first && room == next && signature == hash) return false;
            room = next;
            signature = hash;
            first = false;
            return true;
        }

        public Transform Tracking =>
#if ABPLAYER_PICO
            room;
#else
            room ? room.transform : null;
#endif

        internal int SurfaceCount => signature;

#if ABPLAYER_PICO
        internal Vector3[] Floor => provider ? provider.WindowFloor : null;
        internal IReadOnlyList<WindowBox> Boxes => provider ? provider.WindowBoxes : null;
        public void Dispose() { }
#else
        readonly List<WindowBox> boxCache = new();
        int boxSignature;

        internal Vector3[] Floor
        {
            get
            {
                if (!room || !room.FloorAnchor || room.FloorAnchor.PlaneBoundary2D is not { Count: >= 3 } poly)
                    return null;
                var local = room.transform.worldToLocalMatrix * room.FloorAnchor.transform.localToWorldMatrix;
                var pts = new Vector3[poly.Count];
                for (int i = 0; i < poly.Count; i++)
                    pts[i] = local.MultiplyPoint3x4(poly[i]);
                return pts;
            }
        }

        internal IReadOnlyList<WindowBox> Boxes
        {
            get
            {
                if (!room || room.Anchors == null) return null;
                if (boxSignature == signature) return boxCache;
                boxSignature = signature;
                boxCache.Clear();
                var invRot = Quaternion.Inverse(room.transform.rotation);
                const Labels Ignored = Labels.GLOBAL_MESH | Labels.WALL_FACE | Labels.INNER_WALL_FACE |
                    Labels.CEILING | Labels.FLOOR | Labels.INVISIBLE_WALL_FACE |
                    Labels.WINDOW_FRAME | Labels.DOOR_FRAME | Labels.WALL_ART;
                foreach (var a in room.Anchors)
                {
                    if (!a || a.VolumeBounds is not Bounds box || a.HasAnyLabel(Ignored)) continue;
                    Vector3 center = room.transform.InverseTransformPoint(a.transform.TransformPoint(box.center));
                    Quaternion axes = invRot * a.transform.rotation;
                    Vector3 scale = a.transform.lossyScale;
                    Vector3 size = new(Mathf.Abs(box.size.x * scale.x), Mathf.Abs(box.size.y * scale.y), Mathf.Abs(box.size.z * scale.z));
                    var kind = a.HasAnyLabel(Labels.TABLE) ? WindowBoxKind.Table
                        : a.HasAnyLabel(Labels.BED | Labels.COUCH) ? WindowBoxKind.Seating
                        : a.HasAnyLabel(Labels.SCREEN) ? WindowBoxKind.Panel
                        : WindowBoxKind.Solid;
                    boxCache.Add(new WindowBox(center, axes, size, kind));
                }
                return boxCache;
            }
        }

        public void Dispose() => boxCache.Clear();
#endif

        internal static Rect ExcludeDoor(Matrix4x4 wall,Rect area,Matrix4x4 pose,Rect box)
        {
            var local = wall.inverse * pose;
            var center = local.MultiplyPoint3x4(box.center);
            if (Mathf.Abs(center.z)>.14f || Mathf.Abs(local.m22)<.95f) return area;
            float width = Mathf.Abs(local.m00)*box.width + Mathf.Abs(local.m01)*box.height;
            return OceanWindowFit.AvoidDoor(area,center.x,width);
        }

        // Slide wall mounts onto bare wall space beside a tall wardrobe/cabinet when
        // doing so leaves a usable >= 0.68m opening; otherwise keep the wall candidate.
        internal static Rect CarveWallSolids(Matrix4x4 wall, Rect area, IReadOnlyList<WindowBox> boxes)
        {
            if (boxes == null || boxes.Count == 0 || area.width < .68f) return area;
            var inv = wall.inverse;
            for (int i = 0; i < boxes.Count; i++)
            {
                var box = boxes[i];
                if (box.kind != WindowBoxKind.Solid || !OceanWindowFit.TryVerticalAxis(box.axes, out int upIdx) ||
                    box.size[upIdx] < 1.15f) continue;
                var q = box.axes.normalized;
                Vector3 p = inv.MultiplyPoint3x4(box.center);
                Vector3 wx = inv.MultiplyVector(q * Vector3.right) * (.5f * box.size.x);
                Vector3 wy = inv.MultiplyVector(q * Vector3.up) * (.5f * box.size.y);
                Vector3 wz = inv.MultiplyVector(q * Vector3.forward) * (.5f * box.size.z);
                float hx = Mathf.Abs(wx.x) + Mathf.Abs(wy.x) + Mathf.Abs(wz.x);
                float hy = Mathf.Abs(wx.y) + Mathf.Abs(wy.y) + Mathf.Abs(wz.y);
                float hz = Mathf.Abs(wx.z) + Mathf.Abs(wy.z) + Mathf.Abs(wz.z);
                if (Mathf.Abs(p.z) - hz > .24f || p.y + hy < area.center.y - .25f || p.y - hy > area.center.y + .45f)
                    continue;
                var carved = OceanWindowFit.AvoidDoor(area, p.x, hx * 2f);
                if (carved.width >= .68f) area = carved;
            }
            return area;
        }

        public Transform Fill(OceanWindows windows) => Fill(windows,windows.Opening);

        // Creator mounts use the same polygon inset and door exclusion, without skylights.
        public Transform Fill(OceanWindows windows, System.Action<Matrix4x4,Rect> open)
        {
#if ABPLAYER_PICO
            if (!room || !provider) return null;
            var boxes = windows == null ? Boxes : null;
            foreach (var plane in provider.WindowPlanes)
            {
                if (windows == null && plane.ceiling) continue;
                Vector2 min = plane.boundary[0], max = min;
                foreach (var point in plane.boundary)
                {
                    min = Vector2.Min(min, point);
                    max = Vector2.Max(max, point);
                }
                var candidate = OceanWindowFit.Inset(new Rect(min, max - min), plane.ceiling, windows == null);
                if (windows == null || (windows.IsDome && !plane.ceiling))
                {
                    foreach (var door in provider.WindowDoors)
                        candidate = ExcludeDoor(plane.pose,candidate,door.pose,door.box);
                    candidate = CarveWallSolids(plane.pose, candidate, boxes);
                }
                if (OceanWindowFit.Fit(candidate, plane.boundary, out var inside))
                    open(plane.pose, inside);
            }
            return windows == null || windows.Openings > 0 ? room : null;
#else
            if (!room || room.Anchors == null) return null;
            var space = room.transform.worldToLocalMatrix;
            var boxes = windows == null ? Boxes : null;
            foreach (var a in room.Anchors)
            {
                if (!a) continue;
                var local = space * a.transform.localToWorldMatrix;
                if (windows?.IsDome != true && a.VolumeBounds is Bounds box && !a.HasAnyLabel(Labels.GLOBAL_MESH | Labels.WALL_FACE |
                    Labels.CEILING | Labels.FLOOR | Labels.INVISIBLE_WALL_FACE))
                    windows?.Solid(local,box);
                if (!(a.PlaneRect is Rect plane) || !a.HasAnyLabel(Labels.WALL_FACE | Labels.CEILING)) continue;
                bool ceiling = a.HasAnyLabel(Labels.CEILING);
                if (windows == null && ceiling) continue;
                var candidate = OceanWindowFit.Inset(plane,ceiling,windows == null);
                if (!ceiling)
                {
                    // Reserve the whole door column even if the handle is at a different height.
                    foreach (var door in room.Anchors)
                    {
                        if (!door || !door.HasAnyLabel(Labels.DOOR_FRAME) || !(door.PlaneRect is Rect opening)) continue;
                        var relative = a.transform.worldToLocalMatrix * door.transform.localToWorldMatrix;
                        Vector3 p = relative.MultiplyPoint3x4(opening.center);
                        if (Mathf.Abs(p.z) > .14f || Mathf.Abs(relative.m22) < .95f) continue;
                        candidate = OceanWindowFit.AvoidDoor(candidate, p.x, opening.width);
                    }
                    if (windows == null)
                        candidate = CarveWallSolids(local, candidate, boxes);
                }
                if (OceanWindowFit.Fit(candidate, a.PlaneBoundary2D, out var inside))
                    open(local,inside);
            }
            return windows == null || windows.Openings > 0 ? room.transform : null;
#endif
        }
    }

    // Opt-in creator mounts. Each pivot is the wall contact point, +Z looks outside.
    // The authored left mount carries the encounter. Either side can host it.
    sealed class CreatorWallWindows
    {
        readonly QuestWindowRoom source = new();
        readonly Transform primary, secondary;
        readonly Vector2 size;
        Transform tracking;
        Vector3 origin, forward;
        float nextCheck, warnAt, clearance, screenSlope;
        bool dirty, notified, reuse;
        struct Placement { public Vector3 center; public Quaternion rotation; public float scale, score, angle; public sbyte slotAxis; }
        Placement west, east, back;
        // Valid only for the lifetime of this immutable room snapshot. Never persist room data.
        static (Transform room, int surfaces, Vector2 size, Vector3 seat, Placement west, Placement east, bool floor) last;
        MeshRenderer mask, roomLight;
        Mesh occluderMesh;
        MaterialPropertyBlock lightProps;
        public const float WallOcclusionInset = .14f;
        public bool AnyOpen => tracking && (west.score > 0 || east.score > 0);

        public static CreatorWallWindows Bind(Transform root, Vector3 eye)
        {
            var a = root.Find("ABPWallLeft");
            var b = root.Find("ABPWallRight");
            if (!a || !b || !a.Find("FrameSize") || !b.Find("FrameSize")) return null;
            Vector2 size = a.Find("FrameSize").localScale;
            if (!(size.x > .2f && size.y > .2f && size.x < 20 && size.y < 10) ||
                size != (Vector2)b.Find("FrameSize").localScale) return null;
            var w = new CreatorWallWindows(a, b, size)
            {
                mask = root.Find("ABPWindowOcclusion")?.GetComponent<MeshRenderer>(),
                roomLight = root.Find("RoomRelight")?.GetComponent<MeshRenderer>(),
                reuse = true
            };
            w.source.Request();
            w.Recenter(eye, root.forward);
            return w;
        }

        CreatorWallWindows(Transform a, Transform b, Vector2 dimensions)
        {
            primary = a; secondary = b; size = dimensions;
        }

        public void Dispose()
        {
            source.Dispose();
            if (!occluderMesh) return;
            if (Application.isPlaying) Object.Destroy(occluderMesh);
            else Object.DestroyImmediate(occluderMesh);
            occluderMesh = null;
        }

        public void Recenter(Vector3 eye, Vector3 fallback)
        {
            var player = MyVulkanSurfacePlugin.Instance;
            bool activeVideo = FixedVenueAdapter.IsSeated ||
                (!Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying() && player && player.HasFrame);
            var screen = activeVideo ? Relighted.GetScreenTransform() : null;
            if (screen && !screen.gameObject.activeInHierarchy) screen = null;
            var panel = Relighted.GetUIParentTransform();
            var target = screen ? screen : panel;
            Vector3 heading = target ? Vector3.ProjectOnPlane(target.position-eye, Vector3.up) : Vector3.zero;
            if (heading.sqrMagnitude < .04f && panel)
                heading = Vector3.ProjectOnPlane(panel.position-eye, Vector3.up);
            origin = eye;
            forward = heading.sqrMagnitude > .04f ? heading.normalized : fallback;
            // In catalog mode reserve only the narrow UI panel corridor (~25 deg) instead of +-45 deg,
            // and cap giant free-screen playback cones so side walls beside/ahead of a back-wall seat stay open.
            float spread = screen && heading.sqrMagnitude > .04f
                ? Mathf.Clamp(.5f * Mathf.Abs(screen.lossyScale.x) / heading.magnitude + .06f, .48f, .88f) : .46f;
            clearance = spread;
            screenSlope = spread;
            dirty = true;
            warnAt = Time.unscaledTime + 5;
            Tick();
        }

        public void Tick()
        {
            if (dirty || Time.unscaledTime >= nextCheck)
            {
                nextCheck = Time.unscaledTime + .5f;
                if (source.Changed() || dirty)
                {
                    dirty = false;
                    west = east = back = default;
                    tracking = source.Tracking;
                    int walls = 0;
                    bool floor = false;
                    bool restored = false;
                    bool usedFallback = false;
                    if (tracking && reuse && CanRestore())
                    {
                        west=last.west; east=last.east; floor=last.floor;
                        restored=true;
                    }
                    if (tracking && !restored)
                    {
                        source.Fill(null, (pose,rect) => { walls++; Consider(pose,rect); });
                        if (west.score == 0 && east.score == 0)
                            floor = FitFloorEdges(source.Floor);
                        usedFallback = PromoteFallbackWalls();
                    }
                    if (tracking && (west.score>0 || east.score>0))
                    {
                        if (!restored) Remember(floor);
                        reuse=false;
                    }
                    BindForeground();
                    string side = east.score>west.score ? "right" : west.score>0 ? "left" : "none";
                    Debug.Log($"[ABPlayerEnv] Side windows fitted left={west.score>0} right={east.score>0} candidates={walls} floor={floor} fallback={usedFallback} primary={side} spans={west.angle:F0}/{east.angle:F0} sizes={west.scale*size.x:F2}x{west.scale*size.y:F2}/{east.scale*size.x:F2}x{east.scale*size.y:F2} restored={restored}");
                }
                if (!notified && !source.Pending && Time.unscaledTime >= warnAt && west.score==0 && east.score==0)
                {
                    notified = true;
                    Object.FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include)
                        ?.ShowFeedback("未找到可贴窗的侧墙，请扫描房间并允许空间数据。", 4f);
                }
            }
            // Match the ocean window's tracking origin, never the current camera pose.
            bool preferEast = east.score > west.score;
            Place(primary, preferEast ? east : west);
            Place(secondary, preferEast ? west : east);
            UpdateRoomLight();
            if (mask && mask.enabled)
            {
                if (tracking) mask.transform.SetPositionAndRotation(tracking.position,tracking.rotation);
                else mask.enabled=false;
            }
        }

        void UpdateRoomLight()
        {
            if (!roomLight) return;
            lightProps ??= new MaterialPropertyBlock();
            lightProps.Clear();
            bool openA = primary && primary.gameObject.activeSelf;
            bool openB = secondary && secondary.gameObject.activeSelf;
            if (openA) lightProps.SetMatrix("_ABPWindowFromWorldA", primary.worldToLocalMatrix);
            if (openB) lightProps.SetMatrix("_ABPWindowFromWorldB", secondary.worldToLocalMatrix);
            lightProps.SetVector("_ABPWindowOpen", new Vector4(
                openA ? primary.localScale.x : 0f,
                openB ? secondary.localScale.x : 0f, 1f, 0f));
            roomLight.SetPropertyBlock(lightProps);
        }

        void Place(Transform mount, Placement slot)
        {
            bool show = tracking && slot.score>0;
            if (show)
            {
                mount.SetPositionAndRotation(tracking.TransformPoint(slot.center),tracking.rotation*slot.rotation);
                mount.localScale = Vector3.one * slot.scale;
            }
            if (mount.gameObject.activeSelf != show) mount.gameObject.SetActive(show);
        }

        void Remember(bool floor) => last=(tracking,source.SurfaceCount,size,tracking.InverseTransformPoint(origin),west,east,floor);

        bool IsStrongSide(Placement p) => p.score > 0 && p.angle >= 40f && p.scale * size.x >= 1.25f;

        // A narrow side can still carry the second view. Keep the movie wall clear even in compact rooms.
        bool PromoteFallbackWalls()
        {
            if (IsStrongSide(west) || IsStrongSide(east) || back.score <= 0)
                return false;
            Placement bestSide = east.score > 0 && (west.score <= 0 || east.angle >= west.angle) ? east : west;
            var backPrim = back;
            backPrim.score = Mathf.Max(backPrim.score, bestSide.score + .5f);
            west = backPrim;
            east = bestSide;
            return true;
        }

        bool CanRestore()
        {
            if (!tracking || last.room!=tracking || last.surfaces!=source.SurfaceCount || last.size!=size ||
                (tracking.InverseTransformPoint(origin)-last.seat).sqrMagnitude>.64f) return false;
            // A changed screen can invalidate a previous wall. Test the full trim, not just its centre.
            bool Clear(Placement p, float fallbackSide)
            {
                if (p.score<=0) return true;
                var delta=tracking.TransformPoint(p.center)-origin;
                var q=tracking.rotation*p.rotation;
                var n=q*Vector3.forward;
                if (VisibleSamples(p, tracking.InverseTransformPoint(origin), source.Boxes) < 10) return false;
                if (p.slotAxis == 0)
                    return Vector3.Dot(n, delta) >= .32f && Vector3.Dot(forward, n) <= -.42f;
                float side = p.slotAxis != 0 ? p.slotAxis : fallbackSide;
                var axis=Vector3.Cross(Vector3.up,forward)*side;
                if (Vector3.Dot(n,delta)<.20f || Vector3.Dot(axis,n)<.42f) return false;
                var keep=Quaternion.Inverse(q)*(axis-screenSlope*forward);
                float rim=.5f*(size.x*Mathf.Abs(keep.x)+size.y*Mathf.Abs(keep.y))+
                    .13f*size.y*Mathf.Max(0,keep.z);
                return Vector3.Dot(axis-screenSlope*forward,delta)>rim*p.scale;
            }
            return Clear(last.west,-1) && Clear(last.east,1);
        }

        static Vector4 OcclusionPlane(Placement p)
        {
            // When one side has no window, use -1e6 so max(activeDot, -1e6) == activeDot in Reserve.cginc.
            // Inset active wall planes into the room so wall-mounted screens/trim never erase the window itself.
            if (p.score<=0) return new Vector4(0,0,0,-1e6f);
            var n=p.rotation*Vector3.forward;
            return new Vector4(n.x,n.y,n.z,-Vector3.Dot(n,p.center)+WallOcclusionInset);
        }

        int VisibleSamples(Placement p, Vector3 seat, IReadOnlyList<WindowBox> boxes)
        {
            if (boxes == null || boxes.Count == 0) return 15;
            var plane = OcclusionPlane(p);
            var target = p.center - seat;
            var across = p.rotation * Vector3.right * (size.x * p.scale * .2f);
            var up = p.rotation * Vector3.up * (size.y * p.scale * .3f);
            float reach = 1f - WallOcclusionInset / Vector3.Dot(p.rotation * Vector3.forward, target);
            int hidden = 0, clear = 15;
            // Fit once per room/seat change, against the same thin tops and trimmed seats used by the stencil.
            for (int i = 0; i < boxes.Count; i++)
            {
                var box = boxes[i];
                if (!OceanWindowFit.TryForegroundBounds(box, seat, plane, out var bounds)) continue;
                var inverse = Quaternion.Inverse(box.axes.normalized);
                var start = inverse * (seat - box.center);
                for (int k = 0; k < 15; k++)
                {
                    if ((hidden & (1 << k)) != 0) continue;
                    var dir = inverse * (target + across * (k % 5 - 2) + up * (k / 5 - 1));
                    if (!bounds.IntersectRay(new Ray(start, dir), out float distance) || distance >= reach * dir.magnitude) continue;
                    if (k == 7 || --clear < 10) return 0;
                    hidden |= 1 << k;
                }
            }
            return clear;
        }

        bool FitVisible(ref Placement p, float headroom, IReadOnlyList<WindowBox> boxes)
        {
            if (boxes == null || boxes.Count == 0) return true;
            var seat = tracking.InverseTransformPoint(origin);
            int clear = VisibleSamples(p, seat, boxes);
            if (clear < 10 && headroom > .02f)
            {
                var lift = p.rotation * Vector3.up * (.5f * headroom);
                for (int step = 0; step < 2 && clear < 10; step++)
                {
                    p.center += lift;
                    clear = VisibleSamples(p, seat, boxes);
                }
            }
            p.score *= clear / 15f;
            return clear >= 10;
        }

        void BindForeground()
        {
            if (!mask) return;
            mask.enabled=false;
#if ABPLAYER_PICO
            // Coarse PICO furniture volumes can include bare wall. Use them only to fit legacy mounts.
            if (AnyOpen) Debug.Log("[ABPlayerEnv] Legacy window furniture: placement only");
#else
            if (!tracking || (west.score<=0 && east.score<=0) || !mask.TryGetComponent(out MeshFilter filter)) return;
            Vector4 planeA = OcclusionPlane(west), planeB = OcclusionPlane(east);
            Vector3 seat = tracking.InverseTransformPoint(origin);
            int boxes = OceanWindowFit.BuildForegroundMesh(source.Boxes, seat, planeA, planeB, ref occluderMesh);
            if (boxes <= 0 || !occluderMesh) return;
            var props=new MaterialPropertyBlock();
            props.SetVector("_ABPWallPlaneA",planeA);
            props.SetVector("_ABPWallPlaneB",planeB);
            mask.SetPropertyBlock(props);
            filter.sharedMesh=occluderMesh;
            mask.transform.localScale=Vector3.one;
            mask.enabled=true;
            Debug.Log($"[ABPlayerEnv] Window foreground active boxes={boxes}");
#endif
        }

        // Use measured floor edges only when the room has no usable side wall.
        // Reject tilted or unrelated floors. Never place a free-floating panel by eye distance.
        bool FitFloorEdges(Vector3[] points)
        {
            if (points == null || points.Length < 3 || points.Length > 256) return false;
            var seat = tracking.InverseTransformPoint(origin);
            float level = points[0].y;
            if (!(seat.y-level > .35f && seat.y-level < 2.55f)) return false;
            bool inside = false;
            Vector3 a = points[points.Length-1];
            foreach (var b in points)
            {
                if (!(Mathf.Abs(b.y-level)<.08f && b.sqrMagnitude<1e8f)) return false;
                if ((a.z>seat.z)!=(b.z>seat.z) && seat.x < (b.x-a.x)*(seat.z-a.z)/(b.z-a.z)+a.x)
                    inside = !inside;
                a = b;
            }
            if (!inside) return false;
            a = points[points.Length-1];
            foreach (var b in points)
            {
                var span = Vector3.ProjectOnPlane(b-a,Vector3.up);
                float width = span.magnitude-.34f;
                if (width >= .68f)
                {
                    var center = (a+b)*.5f + Vector3.up*1.24f;
                    var turn = Quaternion.LookRotation(Vector3.Cross(span,Vector3.up),Vector3.up);
                    Consider(Matrix4x4.TRS(center,turn,Vector3.one),new Rect(-width*.5f,-.86f,width,1.72f));
                }
                a = b;
            }
            return west.score>0 || east.score>0;
        }

        void Consider(Matrix4x4 local, Rect rect)
        {
            var plane = tracking.localToWorldMatrix * local;
            Vector3 mid = plane.MultiplyPoint3x4(rect.center);
            Vector3 normal = plane.MultiplyVector(Vector3.forward).normalized;
            if (Mathf.Abs(normal.y)>.15f) return;
            if (Vector3.Dot(normal,mid-origin)<0) normal = -normal;
            var axis = Vector3.Cross(Vector3.up, forward).normalized;
            float side = Vector3.Dot(axis,normal);
            float depth = Vector3.Dot(normal,mid-origin);
            Vector3 horizontal = Vector3.Cross(Vector3.up,normal).normalized;
            Vector3 up = Vector3.Cross(normal,horizontal);
            // Allow rotated plane UVs, but only use an inscribed, upright rectangle.
            Vector3 x = plane.MultiplyVector(Vector3.right).normalized;
            float c = Mathf.Abs(Vector3.Dot(x,horizontal)), s = Mathf.Abs(Vector3.Dot(x,up));
            float fit = Mathf.Min(rect.width/(size.x*c+size.y*s),rect.height/(size.x*s+size.y*c));
            if (!(fit>0)) return;
            float width = c>.999f ? rect.width : s>.999f ? rect.height : size.x*fit;
            float height = c>.999f ? rect.height : s>.999f ? rect.width : size.y*fit;
            if (Mathf.Abs(side)<.45f)
            {
                float facing = Vector3.Dot(forward, normal);
                if (facing > -.45f || depth < .38f) return;
                fit = Mathf.Min(fit, (depth - .16f) / (.13f * size.y));
                if (!(fit > 0)) return;
                float nearestF = Vector3.Dot(origin - mid, horizontal);
                float offsetF = Mathf.Clamp(nearestF, -.5f * width, .5f * width) - nearestF;
                float rangeF = Mathf.Sqrt(depth * depth + offsetF * offsetF);
                fit = Mathf.Min(fit, 2.65f * rangeF / size.x);
                if (!(fit * size.x >= .68f && fit * size.y >= .35f)) return;
                float hwF = .5f * size.x * fit, freeYF = .5f * (height - size.y * fit);
                float hF = Mathf.Clamp(nearestF, -.5f * width + hwF, .5f * width - hwF);
                float yF = Mathf.Clamp(Vector3.Dot(origin - mid, up), -freeYF, freeYF);
                Vector3 centerF = mid + horizontal * hF + up * yF;
                var deltaF = centerF - origin;
                float alignF = Vector3.Dot(-forward, deltaF.normalized);
                if (alignF < .45f) return;
                float angleF = Vector3.Angle(deltaF - horizontal * hwF, deltaF + horizontal * hwF);
                float scoreF = alignF * alignF * Mathf.Min(1f, angleF / 72f) / Mathf.Max(.55f, deltaF.magnitude);
                if (scoreF <= back.score) return;
                var candidateF = new Placement { score = scoreF, scale = fit, angle = angleF, slotAxis = 0,
                    center = tracking.InverseTransformPoint(centerF),
                    rotation = Quaternion.Inverse(tracking.rotation) * Quaternion.LookRotation(normal, up) };
                if (FitVisible(ref candidateF, freeYF - yF, source.Boxes) && candidateF.score > back.score)
                    back = candidateF;
                return;
            }
            if (depth<.22f) return;
            fit = Mathf.Min(fit, (depth - .12f) / (.13f * size.y));
            if (!(fit>0)) return;
            Vector3 outward = axis*Mathf.Sign(side);
            Vector3 keep = outward - clearance*forward;
            // Aim for ~90 degrees of clear glass from the entry seat. Never resize on head motion.
            float denom = Vector3.Dot(horizontal,forward);
            float nearest = Vector3.Dot(origin-mid,horizontal);
            float beside = Mathf.Abs(denom) > .15f ? -Vector3.Dot(mid-origin,forward) / denom : nearest;
            float target = Mathf.Lerp(nearest,beside,.72f);
            float offset = Mathf.Clamp(target,-.5f*width,.5f*width)-nearest;
            float range = Mathf.Sqrt(depth*depth+offset*offset);
            fit = Mathf.Min(fit,2.24f*range/size.x);
            // Include the protruding rim when reserving the screen's viewing cone.
            float lo = -.5f*width, hi = -lo;
            float rim = .13f*size.y*fit*Mathf.Max(0,Vector3.Dot(keep,normal));
            float d = Vector3.Dot(keep,mid-origin) - .05f - rim - .5f*height*Mathf.Abs(Vector3.Dot(keep,up));
            float slope = Vector3.Dot(keep,horizontal);
            if (slope>.0001f) lo=Mathf.Max(lo,-d/slope);
            else if (slope<-.0001f) hi=Mathf.Min(hi,-d/slope);
            else if (d<0) return;
            // Keep the centre beside the seat even on oblique walls. Limit only
            // the half-width that would force that centre too far behind the viewer.
            Vector3 rear = outward + .86f*forward;
            float turn = Vector3.Dot(rear,horizontal), gap = Vector3.Dot(rear,mid-origin);
            float first = lo, last = hi;
            if (turn>.0001f) first=Mathf.Max(lo,-gap/turn);
            else if (turn<-.0001f) last=Mathf.Min(hi,-gap/turn);
            else if (gap<0) return;
            float span=Mathf.Min(hi-lo,2*Mathf.Min(hi-first,last-lo));
            fit=Mathf.Min(fit,span/size.x);
            if (!(fit*size.x>=.68f && fit*size.y>=.35f)) return;
            float hw=.5f*size.x*fit, freeY=.5f*(height-size.y*fit);
            float h = Mathf.Clamp(target,Mathf.Max(lo+hw,first),Mathf.Min(hi-hw,last));
            float y = Mathf.Clamp(Vector3.Dot(origin-mid,up),-freeY,freeY);
            Vector3 center=mid+horizontal*h+up*y;
            var delta=center-origin;
            float align=Vector3.Dot(outward,delta.normalized);
            if (align<.35f || Vector3.Dot(keep,delta)<hw*Mathf.Abs(slope)) return;
            // Prefer a close, broad side view. A sliver of wall or an edge-on
            // opening should not take the encounter away from a usable window.
            float angle=Vector3.Angle(delta-horizontal*hw,delta+horizontal*hw);
            float score=align*align*Mathf.Min(1f,angle/72f)/Mathf.Max(.55f,delta.magnitude);
            ref Placement slot=ref (side<0 ? ref west : ref east);
            if (score<=slot.score) return;
            var candidate=new Placement { score=score, scale=fit, angle=angle, slotAxis=(sbyte)(side<0 ? -1 : 1),
                center=tracking.InverseTransformPoint(center),
                rotation=Quaternion.Inverse(tracking.rotation)*Quaternion.LookRotation(normal,up) };
            if (FitVisible(ref candidate, freeY - y, source.Boxes) && candidate.score > slot.score)
                slot = candidate;
        }

#if UNITY_EDITOR
        internal static void Check()
        {
            var room=new GameObject("Creator wall test").transform;
            var a=new GameObject("Left").transform; var b=new GameObject("Right").transform;
            try
            {
                var w=new CreatorWallWindows(a,b,new Vector2(4.97f,2.62f)) {
                    tracking=room, origin=new Vector3(0,1.55f,0),forward=Vector3.forward,clearance=1
                };
                void Wall(Vector3 at,float angle) => w.Consider(Matrix4x4.TRS(at,Quaternion.Euler(0,angle,0),Vector3.one),
                    new Rect(-2.6f,-.88f,5.2f,1.76f));
                Wall(new Vector3(0,1.6f,2),180);
                Wall(new Vector3(0,1.6f,-2),0);
                if (w.west.score>0 || w.east.score>0) throw new System.Exception("Window on screen axis");
                Wall(new Vector3(1.55f,1.6f,.3f),-90);
                w.nextCheck=float.PositiveInfinity;
                w.Tick();
                if (!a.gameObject.activeSelf || b.gameObject.activeSelf || a.forward.x<.999f)
                    throw new System.Exception("Single wall must keep the main visitor");
                Wall(new Vector3(-2.33f,1.6f,0),-90);
                w.Tick();
                if (!b.gameObject.activeSelf || Mathf.Abs(a.position.x-1.55f)>.001f ||
                    Mathf.Abs(b.position.x+2.33f)>.001f || a.forward.x<.999f || b.forward.x>-.999f)
                    throw new System.Exception("Closer right wall did not receive the encounter");
                foreach(var t in new[]{a,b})
                    if (t.position.z+t.localScale.x*2.485f>=Mathf.Abs(t.position.x) || t.localScale.y*2.62f>1.761f)
                        throw new System.Exception("Window crosses screen or wall edge");
                w.west=w.east=default;
                var wallRect=OceanWindowFit.Inset(new Rect(-3,0,6,2.6f),false,true);
                void LargeWall(float x) => w.Consider(Matrix4x4.TRS(new Vector3(x,0,0),
                    Quaternion.Euler(0,Mathf.Sign(x)*90,0),Vector3.one),wallRect);
                LargeWall(-1.05f); LargeWall(2.6f);
                w.Tick();
                if (a.position.x>0 || b.position.x<0 || b.localScale.x<1.6f*a.localScale.x ||
                    b.localScale.x*2.62f>2.401f || b.localScale.x*2.62f<2.39f)
                    throw new System.Exception("Window size did not adapt to distance and wall height");
                foreach(var t in new[]{a,b})
                foreach(float edge in new[]{-2.485f,2.485f})
                {
                    var corner=t.TransformPoint(new Vector3(edge,0,-.324f));
                    if(corner.z>=Mathf.Abs(corner.x)) throw new System.Exception("Rim intruded on screen");
                }
                float nearSpan=w.west.angle, farSpan=w.east.angle;
                var oblique=new CreatorWallWindows(a,b,w.size) {
                    tracking=room, origin=new Vector3(0,1.2f,0),
                    forward=Quaternion.Euler(0,210,0)*Vector3.forward,clearance=1
                };
                oblique.Consider(Matrix4x4.TRS(new Vector3(2.87f,0,1.28f),Quaternion.Euler(0,90,0),Vector3.one),
                    OceanWindowFit.Inset(new Rect(-2,0,4,2.6f),false,true));
                if (oblique.west.score<=0 || oblique.west.angle<45f)
                    throw new System.Exception("Oblique wall lost its window");
                var lockedScale=a.localScale; var locked=a.position;
                w.origin+=new Vector3(.36f,.18f,.27f);
                w.Tick();
                if(a.position!=locked || a.localScale!=lockedScale)
                    throw new System.Exception("Mount resized when the viewer moved");
                w.origin=new Vector3(0,1.55f,0);
                w.west=w.east=default;
                LargeWall(-1.05f);
                w.Consider(Matrix4x4.TRS(new Vector3(.85f,1.55f,0),Quaternion.Euler(0,90,0),Vector3.one),
                    new Rect(-.36f,-.6f,.72f,1.2f));
                w.Tick();
                if (a.position.x>0 || !b.gameObject.activeSelf) throw new System.Exception("Sliver stole encounter");
                Debug.Log($"[ABPlayerPICO] Near encounter, distance sizing, wall cap and locked scale passed spans={nearSpan:F1}/{farSpan:F1}");
                locked=a.position;
                a.SetPositionAndRotation(Vector3.one,Quaternion.Euler(0,73,0));
                w.Tick();
                if (a.position!=locked) throw new System.Exception("Window followed parent");
                room.SetPositionAndRotation(new Vector3(4,.2f,-1),Quaternion.Euler(0,131,0));
                w.Tick();
                if ((a.position-room.TransformPoint(locked)).sqrMagnitude>1e-7f) throw new System.Exception("Room origin drift");
#if ABPLAYER_PICO
                MrukRoomRelight.CheckWindowSnapshots();
                w.mask = a.gameObject.AddComponent<MeshRenderer>();
                w.BindForeground();
                if (w.mask.enabled || w.occluderMesh)
                    throw new System.Exception("PICO legacy window clipping must stay disabled");
                w.mask = null;
#endif
                var boxMesh = new List<Vector3>();
                var zUpCenter = Vector3.up * .4f;
                OceanWindowFit.AppendWindowBox(boxMesh, true, zUpCenter, Quaternion.Euler(90, 0, 0), new Vector3(1.2f, .6f, .8f));
                OceanWindowFit.AppendWindowBox(boxMesh, false, Vector3.zero, Quaternion.identity, new Vector3(1f, .8f, .5f));
                if (boxMesh.Count != 72 || boxMesh.GetRange(0, 36).Exists(p => p.y < .754f || p.y > .801f))
                    throw new System.Exception("Cross-platform window furniture box failed legroom or volume bounds");
                for (int i = 36; i < 72; i += 3)
                    if (Vector3.Dot(Vector3.Cross(boxMesh[i + 1] - boxMesh[i], boxMesh[i + 2] - boxMesh[i]), boxMesh[i]) <= 0f)
                        throw new System.Exception("Window furniture box triangle did not face outward");
                var singleWest = new Placement { score = 1f, center = new Vector3(-2f, 1.5f, 0f), rotation = Quaternion.LookRotation(Vector3.left, Vector3.up) };
                Vector4 pA = OcclusionPlane(singleWest), pB = OcclusionPlane(default);
                // A 2cm wall-mounted screen (-1.98m) must be clipped (-max < 0), while a desk (-1.2m) must occlude (-max > 0).
                float flushClip = -Mathf.Max(Vector4.Dot(pA, new Vector4(-1.98f, 1.5f, 0f, 1f)), Vector4.Dot(pB, new Vector4(-1.98f, 1.5f, 0f, 1f)));
                float roomKeep = -Mathf.Max(Vector4.Dot(pA, new Vector4(-1.2f, 1.5f, 0f, 1f)), Vector4.Dot(pB, new Vector4(-1.2f, 1.5f, 0f, 1f)));
                if (!(flushClip < 0f && roomKeep > 0f))
                    throw new System.Exception("Single-window occlusion plane failed wall-inset or inactive sentinel");
                // Seated viewer on a bed/chair box must never self-occlude, while distant furniture still occludes.
                Mesh filtered = null;
                try
                {
                    var sampleBoxes = new[]
                    {
                        new WindowBox(new Vector3(0f, .55f, -.1f), Quaternion.identity, new Vector3(1.8f, 1.1f, 2f), WindowBoxKind.Seating),
                        new WindowBox(new Vector3(-1.95f, 1.4f, .5f), Quaternion.identity, new Vector3(.08f, .7f, 1.2f), WindowBoxKind.Panel),
                        new WindowBox(new Vector3(-1.2f, .55f, .8f), Quaternion.identity, new Vector3(.9f, 1.1f, .7f), WindowBoxKind.Seating)
                    };
                    int kept = OceanWindowFit.BuildForegroundMesh(sampleBoxes, new Vector3(0f, 1.23f, -.08f), pA, pB, ref filtered);
                    if (kept != 1 || !filtered || filtered.vertexCount != 36)
                        throw new System.Exception("Viewer seat box or wall-mounted panel leaked into window occluders");
                    foreach (var v in filtered.vertices)
                        if (v.y > .46f) throw new System.Exception("Distant seating backrest filled upper window air");
                }
                finally { if (filtered) Object.DestroyImmediate(filtered); }
                var carved = QuestWindowRoom.CarveWallSolids(Matrix4x4.identity, new Rect(-1.6f, 0f, 3.2f, 2.4f),
                    new[] { new WindowBox(new Vector3(-1.05f, 1.0f, -.15f), Quaternion.identity, new Vector3(.9f, 2.0f, .55f), WindowBoxKind.Solid) });
                if (carved.xMin < -.5f || carved.width < 1.9f)
                    throw new System.Exception("Tall wall cabinet was not carved from side wall candidate");
                var original=last;
                try
                {
                    var again=new CreatorWallWindows(a,b,w.size) {
                        tracking=room,origin=room.TransformPoint(w.origin+new Vector3(.04f,.06f,-.05f)),
                        forward=room.rotation*Vector3.forward,screenSlope=.65f
                    };
                    // Remember uses the seat in the original tracking space.
                    w.origin=room.TransformPoint(w.origin);
                    w.Remember(false);
                    if (!again.CanRestore()) throw new System.Exception("A small lean lost the saved windows");
                    again.forward=room.rotation*Vector3.right;
                    if (again.CanRestore()) throw new System.Exception("Restored across a moved screen");
                    again.forward=room.rotation*Vector3.forward;
                    again.tracking=a;
                    if (again.CanRestore()) throw new System.Exception("Reused a stale room scan");
                    var door=QuestWindowRoom.ExcludeDoor(Matrix4x4.identity,new Rect(-2,0,4,2.4f),
                        Matrix4x4.TRS(Vector3.right,Quaternion.Euler(0,0,90),Vector3.one),new Rect(-1,-.45f,2,.9f));
                    if (Mathf.Abs(door.xMax-.42f)>.001f) throw new System.Exception("Window crosses door");
                    Debug.Log("[ABPlayerEnv] Window boxes, seat clearance, cabinet carve, wall-inset occlusion and restore passed");
                }
                finally { last=original; }
                w.west=w.east=default;
                room.SetPositionAndRotation(Vector3.zero,Quaternion.identity);
                w.origin=new Vector3(-.2f,1.2f,-.25f);
                w.forward=new Vector3(.24f,0,.97f).normalized;
                Wall(new Vector3(0,1.6f,2),180);
                Wall(new Vector3(0,1.6f,-2),0);
                var outline=new[]{new Vector3(-1.7f,0,-2),new Vector3(2,0,-2),new Vector3(2,0,2),new Vector3(-1.7f,0,2)};
                if (w.west.score>0 || w.east.score>0 || !w.FitFloorEdges(outline))
                    throw new System.Exception("Two end walls blocked both floor sides");
                w.Tick();
                if (!a.gameObject.activeSelf || !b.gameObject.activeSelf ||
                    Mathf.Abs(Mathf.Min(a.position.x,b.position.x)+1.7f)>.001f ||
                    Mathf.Abs(Mathf.Max(a.position.x,b.position.x)-2)>.001f)
                    throw new System.Exception("Side windows missed scanned perimeter");
                foreach(var mount in new[]{a,b})
                foreach(float end in new[]{-2.485f,2.485f})
                {
                    var delta=mount.TransformPoint(new Vector3(end,0,0))-w.origin;
                    if (Mathf.Abs(Vector3.Dot(delta,Vector3.Cross(Vector3.up,w.forward)))<Vector3.Dot(delta,w.forward))
                        throw new System.Exception("Floor window crossed screen");
                }
                // Seated near a back wall in catalog mode: both side walls extending forward must open wide.
                var backWallSeat = new CreatorWallWindows(a, b, w.size)
                {
                    tracking = room, origin = new Vector3(0f, 1.23f, -.08f), forward = Vector3.forward, clearance = .46f
                };
                backWallSeat.Consider(Matrix4x4.TRS(new Vector3(-1.05f, 1.3f, 1.55f), Quaternion.Euler(0, -90, 0), Vector3.one),
                    new Rect(-1.45f, -1.1f, 2.9f, 2.2f));
                backWallSeat.Consider(Matrix4x4.TRS(new Vector3(1.05f, 1.3f, 1.55f), Quaternion.Euler(0, 90, 0), Vector3.one),
                    new Rect(-1.45f, -1.1f, 2.9f, 2.2f));
                if (backWallSeat.west.angle < 48f || backWallSeat.east.angle < 48f)
                    throw new System.Exception($"Back-wall catalog seat pinched side windows ({backWallSeat.west.angle:F1}/{backWallSeat.east.angle:F1})");
                // A wide panel wall must never win, even when both side walls are pinched.
                var compact = new CreatorWallWindows(a, b, w.size)
                {
                    tracking = room, origin = new Vector3(.20f, 1.22f, -.10f), forward = Vector3.forward, clearance = .46f
                };
                compact.Consider(Matrix4x4.TRS(new Vector3(-.78f, 1.21f, .72f), Quaternion.identity, Vector3.one), new Rect(-1.245f, -1.11f, 2.49f, 2.22f));
                if (compact.PromoteFallbackWalls())
                    throw new System.Exception("A front-only scan put the visitor behind the movie");
                compact.Consider(Matrix4x4.TRS(new Vector3(-.97f, 1.21f, -1.42f), Quaternion.Euler(0, 180, 0), Vector3.one), new Rect(-1.435f, -1.11f, 2.87f, 2.22f));
                compact.Consider(Matrix4x4.TRS(new Vector3(.57f, 1.21f, .16f), Quaternion.Euler(0, 90, 0), Vector3.one), new Rect(-.47f, -1.11f, .94f, 2.22f));
                compact.Consider(Matrix4x4.TRS(new Vector3(-2.13f, 1.21f, .195f), Quaternion.Euler(0, -90, 0), Vector3.one), new Rect(-.425f, -1.11f, .85f, 2.22f));
                if (!compact.PromoteFallbackWalls() || compact.west.center.z >= 0 || compact.west.angle < 70f || compact.west.scale * w.size.x < 1.6f ||
                    compact.east.score <= 0 || compact.east.angle < 50f)
                    throw new System.Exception($"Compact bedroom fallback failed ({compact.west.angle:F1}/{compact.east.angle:F1})");
                if (backWallSeat.PromoteFallbackWalls())
                    throw new System.Exception("Strong side walls should not promote the back wall");
                var savedCompact = last;
                try
                {
                    compact.Remember(false);
                    if (!compact.CanRestore()) throw new System.Exception("Rear window failed restore");
                    compact.forward = Vector3.back;
                    if (compact.CanRestore()) throw new System.Exception("Old rear window now overlaps the screen");
                }
                finally { last = savedCompact; }
                var mountTest = new Placement { center = compact.origin + Vector3.back * 2, score = 1,
                    rotation = Quaternion.LookRotation(Vector3.back, Vector3.up), scale = .4f };
                var monitor = new WindowBox(compact.origin + new Vector3(0,-.2f,-1), Quaternion.Euler(0,12,0),
                    new Vector3(1.5f,.6f,.08f), WindowBoxKind.Panel);
                var covered = mountTest;
                if (compact.FitVisible(ref covered, 0, new[]{monitor}))
                    throw new System.Exception("Occluded eye was accepted as a full window");
                if (!compact.FitVisible(ref mountTest, .68f, new[]{monitor}) || mountTest.center.y < compact.origin.y+.33f ||
                    mountTest.center.y > compact.origin.y+.681f)
                    throw new System.Exception("A clear higher placement was missed");
                var flush = new WindowBox(compact.origin + Vector3.back * 1.95f, Quaternion.identity,
                    new Vector3(2,2,.08f), WindowBoxKind.Panel);
                if (compact.VisibleSamples(mountTest,compact.origin,new[]{flush}) != 15)
                    throw new System.Exception("Flush wall panel vetoed a window");
                Debug.Log("[ABPlayerEnv] Clear centre, monitor clearance, rear fallback and screen exclusion passed");
                w.west=w.east=default;
                w.origin=new Vector3(5,1.2f,0);
                if (w.FitFloorEdges(outline)) throw new System.Exception("Used another room's floor");
                w.origin=new Vector3(0,1.2f,0);
                outline[2].y=.25f;
                if (w.FitFloorEdges(outline)) throw new System.Exception("Tilted floor");
                w.forward=Vector3.forward;
                w.Consider(Matrix4x4.TRS(new Vector3(1.6f,1.5f,0),Quaternion.Euler(0,90,0),Vector3.one),
                    new Rect(-.44f,-.8f,.88f,1.6f));
                if (w.east.score<=0) throw new System.Exception("Rejected a narrow usable wall");
                Debug.Log("[ABPlayerEnv] Partial scans, floor edges, back-wall catalog seat and narrow walls passed");
                w.tracking=null;
                w.Tick();
                if (a.gameObject.activeSelf || b.gameObject.activeSelf) throw new System.Exception("Windows without room");
                Debug.Log("[ABPlayerPICO] Side wall fit, screen clearance, one-wall fallback and room tracking passed");
            }
            finally
            {
                Object.DestroyImmediate(a.gameObject); Object.DestroyImmediate(b.gameObject); Object.DestroyImmediate(room.gameObject);
            }
        }
#endif
    }

    public static class OceanWindowFit
    {
#if UNITY_EDITOR
        public static void CheckCreatorWindows()
        {
            CreatorWallWindows.Check();
            OceanWindows.CheckDome();
        }
#endif
        internal static bool TryVerticalAxis(Quaternion axes, out int index)
        {
            index = 1;
            float qNorm = axes.x * axes.x + axes.y * axes.y + axes.z * axes.z + axes.w * axes.w;
            if (!float.IsFinite(qNorm) || qNorm < .25f || qNorm > 4f) return false;
            var q = axes.normalized;
            Vector3 x = q * Vector3.right, y = q * Vector3.up, z = q * Vector3.forward;
            index = Mathf.Abs(x.y) > Mathf.Abs(y.y) ? 0 : 1;
            if (Mathf.Abs(z.y) > Mathf.Abs(index == 0 ? x.y : y.y)) index = 2;
            Vector3 up = index == 0 ? x : index == 1 ? y : z;
            return Mathf.Abs(up.y) >= .90f;
        }

        internal static int BuildForegroundMesh(IReadOnlyList<WindowBox> boxes, Vector3 seat,
            Vector4 planeA, Vector4 planeB, ref Mesh mesh)
        {
            if (boxes == null || boxes.Count == 0) return 0;
            var points = new List<Vector3>(boxes.Count * 36);
            int kept = 0;
            for (int i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                if (!ShouldOccludeWindow(in b, seat, planeA, planeB)) continue;
                int before = points.Count;
                AppendWindowBox(points, b.kind, b.center, b.axes, b.size);
                if (points.Count > before) kept++;
            }
            if (points.Count == 0) return 0;
            if (!mesh)
            {
                mesh = new Mesh
                {
                    name = "Scanned room foreground",
                    hideFlags = HideFlags.DontSave,
                    indexFormat = UnityEngine.Rendering.IndexFormat.UInt32
                };
            }
            else mesh.Clear();
            mesh.SetVertices(points);
            var indices = new int[points.Count];
            for (int i = 0; i < indices.Length; i++) indices[i] = i;
            mesh.triangles = indices;
            return kept;
        }

        internal static bool ShouldOccludeWindow(in WindowBox box, Vector3 seat, Vector4 planeA, Vector4 planeB)
        {
            if (!TryVerticalAxis(box.axes, out int upIdx) ||
                !float.IsFinite(box.center.x) || !float.IsFinite(box.center.y) || !float.IsFinite(box.center.z) ||
                box.center.sqrMagnitude >= 1e8f ||
                !(box.size.x >= .01f && box.size.y >= .01f && box.size.z >= .01f &&
                  box.size.x <= 6f && box.size.y <= 6f && box.size.z <= 6f)) return false;
            var q = box.axes.normalized;
            Vector3 rel = Quaternion.Inverse(q) * (seat - box.center);
            Vector3 half = box.size * .5f;
            int u1 = (upIdx + 1) % 3, u2 = (upIdx + 2) % 3;
            float dx = Mathf.Max(0f, Mathf.Abs(rel[u1]) - half[u1]);
            float dz = Mathf.Max(0f, Mathf.Abs(rel[u2]) - half[u2]);
            float dy = Mathf.Max(0f, Mathf.Abs(rel[upIdx]) - half[upIdx]);
            // Never let the chair, sofa or bed the viewer is sitting on wrap the camera in Stencil 16.
            if (box.kind == WindowBoxKind.Seating && dx * dx + dz * dz < .42f * .42f && dy < .75f)
                return false;
            if (dx * dx + dz * dz + dy * dy < .24f * .24f)
                return false;
            if (box.kind == WindowBoxKind.Panel)
            {
                float thickness = Mathf.Min(box.size.x, Mathf.Min(box.size.y, box.size.z));
                Vector4 p = new(box.center.x, box.center.y, box.center.z, 1f);
                if (thickness < .18f && Mathf.Max(Vector4.Dot(planeA, p), Vector4.Dot(planeB, p)) > -.16f)
                    return false;
            }
            return true;
        }

        internal static bool TryForegroundBounds(in WindowBox box, Vector3 seat, Vector4 plane, out Bounds bounds)
        {
            bounds = default;
            if (!ShouldOccludeWindow(box, seat, plane, plane)) return false;
            var axes = box.axes.normalized;
            var offset = Vector3.zero;
            var size = box.size;
            if (!TrimBox(box.kind, axes, ref offset, ref size)) return false;
            bounds = new Bounds(Quaternion.Inverse(axes) * offset, size);
            return true;
        }

        public static void AppendWindowBox(List<Vector3> mesh, bool tableTopOnly, Vector3 center,
            Quaternion axes, Vector3 size)
            => AppendWindowBox(mesh, tableTopOnly ? WindowBoxKind.Table : WindowBoxKind.Solid, center, axes, size);

        internal static void AppendWindowBox(List<Vector3> mesh, WindowBoxKind kind, Vector3 center,
            Quaternion axes, Vector3 size)
        {
            float qNorm = axes.x * axes.x + axes.y * axes.y + axes.z * axes.z + axes.w * axes.w;
            if (!float.IsFinite(center.x) || !float.IsFinite(center.y) || !float.IsFinite(center.z) ||
                center.sqrMagnitude >= 1e8f || !float.IsFinite(qNorm) || qNorm < .25f || qNorm > 4f ||
                !(size.x >= .01f && size.y >= .01f && size.z >= .01f &&
                  size.x <= 6f && size.y <= 6f && size.z <= 6f)) return;
            axes = axes.normalized;
            if (!TrimBox(kind, axes, ref center, ref size)) return;
            var x = axes * Vector3.right * size.x;
            var y = axes * Vector3.up * size.y;
            var z = axes * Vector3.forward * size.z;
            var a = center - (x + y + z) * .5f;
            void Face(Vector3 p, Vector3 u, Vector3 v, Vector3 outward)
            {
                if (Vector3.Dot(Vector3.Cross(u, v), outward) < 0f) { var tmp = u; u = v; v = tmp; }
                mesh.Add(p); mesh.Add(p + u); mesh.Add(p + v);
                mesh.Add(p + v); mesh.Add(p + u); mesh.Add(p + u + v);
            }
            Face(a, x, y, -z); Face(a + z, x, y, z);
            Face(a, x, z, -y); Face(a + y, x, z, y);
            Face(a, y, z, -x); Face(a + x, y, z, x);
        }

        static bool TrimBox(WindowBoxKind kind, Quaternion axes, ref Vector3 center, ref Vector3 size)
        {
            if (kind is WindowBoxKind.Table or WindowBoxKind.Seating)
            {
                var x = axes * Vector3.right;
                var y = axes * Vector3.up;
                var z = axes * Vector3.forward;
                int i = Mathf.Abs(x.y) > Mathf.Abs(y.y) ? 0 : 1;
                if (Mathf.Abs(z.y) > Mathf.Abs(i == 0 ? x.y : y.y)) i = 2;
                var up = i == 0 ? x : i == 1 ? y : z;
                if (Mathf.Abs(up.y) < .94f) return false;
                if (kind == WindowBoxKind.Table)
                {
                    // Keep legroom visible. Pick the most vertical axis even on Z-up scans.
                    float thickness = Mathf.Min(size[i], .045f);
                    center += up * (Mathf.Sign(up.y) * .5f * (size[i] - thickness));
                    size[i] = thickness;
                }
                else
                {
                    // Strip empty air above a bed/sofa mattress caused by a tall headboard/backrest.
                    float thickness = Mathf.Min(size[i], .45f);
                    center -= up * (Mathf.Sign(up.y) * .5f * (size[i] - thickness));
                    size[i] = thickness;
                }
            }
            return true;
        }

        public static Rect Inset(Rect plane, bool ceiling, bool creator = false)
        {
            // Creator frames already include a solid sill. Keep clearance around the outer flange.
            if (creator) return Rect.MinMaxRect(plane.xMin+.10f,plane.yMin+.10f,plane.xMax-.10f,plane.yMax-.10f);
            float top = plane.yMax - .17f;
            float bottom = plane.yMin + (ceiling ? .17f : Mathf.Min(.68f,plane.height * .28f));
            return Rect.MinMaxRect(plane.xMin+.17f, bottom, plane.xMax-.17f, top);
        }
        public static Rect AvoidDoor(Rect r, float center, float width)
        {
            float left = center - width*.5f-.13f, right = center + width*.5f+.13f;
            if (left >= r.xMax || right <= r.xMin) return r;
            if (left - r.xMin > r.xMax - right) r.xMax = left;
            else r.xMin = right;
            return r;
        }

        // For an L-shaped ceiling, require the center inside and reject any rectangle
        // whose interior the polygon crosses, including thin recesses between corners.
        public static bool Fit(Rect r, List<Vector2> polygon, out Rect best)
        {
            best = default;
            if (r.width < .68f || r.height < .55f) return false;
            if (polygon == null || polygon.Count < 3 || Contains(polygon, r)) { best = r; return true; }
            float area = 0;
            for (int nx=6; nx>=2; --nx)
            for (int ny=6; ny>=2; --ny)
            {
                var size = new Vector2(r.width*nx/6f,r.height*ny/6f);
                if (size.x < .68f || size.y < .55f || size.x*size.y <= area) continue;
                for (int x=0;x<=6-nx;x++)
                for (int y=0;y<=6-ny;y++)
                {
                    Rect test = new(r.min + new Vector2(r.width*x/6f,r.height*y/6f), size);
                    if (!Contains(polygon,test)) continue;
                    best = test; area = size.x*size.y;
                }
            }
            return area > 0;
        }

        static bool Contains(List<Vector2> points, Rect r)
        {
            bool inside = false;
            Vector2 c = r.center, a = points[points.Count-1];
            foreach (Vector2 b in points)
            {
                if ((a.y>c.y)!=(b.y>c.y) && c.x < (b.x-a.x)*(c.y-a.y)/(b.y-a.y)+a.x) inside = !inside;
                float lo=0, hi=1;
                if (Intersect(a.x,b.x-a.x,r.xMin-.065f,r.xMax+.065f,ref lo,ref hi) &&
                    Intersect(a.y,b.y-a.y,r.yMin-.065f,r.yMax+.065f,ref lo,ref hi)) return false;
                a=b;
            }
            return inside;
        }
        static bool Intersect(float p,float d,float low,float high,ref float lo,ref float hi)
        {
            if (Mathf.Abs(d)<.00001f) return p>=low && p<=high;
            float a = (low-p)/d, b=(high-p)/d;
            lo=Mathf.Max(lo,Mathf.Min(a,b)); hi=Mathf.Min(hi,Mathf.Max(a,b));
            return lo<=hi;
        }
    }
}
